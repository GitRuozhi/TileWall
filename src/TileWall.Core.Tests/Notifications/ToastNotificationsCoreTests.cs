using System.Text.Json;
using TileWall.Core.Exchange;
using TileWall.Core.Grid;
using TileWall.Core.Notifications;
using TileWall.Core.Wall;
using Xunit;

namespace TileWall.Core.Tests.Notifications;

public sealed class ToastNotificationsCoreTests
{
    [Fact]
    public void ToastXmlParser_ParsesToastGenericAndDataBinding_IgnoresActions()
    {
        const string xml = """
            <toast launch="action=open">
              <visual>
                <binding template="ToastGeneric">
                  <text>{sender}</text>
                  <text>Line 1: {msg}</text>
                  <text>Line 2</text>
                  <text placement="attribution">Via QQ</text>
                </binding>
              </visual>
              <actions>
                <input id="reply" type="text" placeHolderContent="Reply" />
                <action content="Send" arguments="send" />
              </actions>
            </toast>
            """;
        var data = new Dictionary<string, string> { ["sender"] = "产品群", ["msg"] = "今晚发版" };

        var parsed = ToastXmlParser.Parse(xml, data);

        Assert.Equal("产品群", parsed.Title);
        Assert.Equal("Line 1: 今晚发版\nLine 2", parsed.Body);
    }

    [Fact]
    public void ToastXmlParser_SupportsProgressFallbackAndRejectsDtdOrOversize()
    {
        const string progressXml = """
            <toast>
              <visual>
                <binding template="ToastGeneric">
                  <text>Download</text>
                  <progress title="TileWall.msix" status="Downloading" valueStringOverride="75%" />
                </binding>
              </visual>
            </toast>
            """;
        var progress = ToastXmlParser.Parse(progressXml);
        Assert.Equal("Download", progress.Title);
        Assert.Equal("TileWall.msix · Downloading · 75%", progress.Body);

        const string dtdXml = "<!DOCTYPE toast [<!ENTITY x \"boom\">]><toast><visual><binding template=\"ToastGeneric\"><text>&x;</text></binding></visual></toast>";
        Assert.True(ToastXmlParser.Parse(dtdXml).IsEmpty);

        var oversized = "<toast><visual><binding template=\"ToastGeneric\"><text>" +
            new string('a', ToastXmlParser.MaxPayloadLength + 10) +
            "</text></binding></visual></toast>";
        Assert.True(ToastXmlParser.Parse(oversized).IsEmpty);
    }

    [Fact]
    public void BuildSnapshot_FiltersExpiredAndReboot_DeduplicatesAndCapsAtFive()
    {
        var boot = new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);
        var now = boot.AddHours(2);

        var items = new List<ToastNotificationItem>
        {
            // Expired -> dropped
            new("expired", null, null, now.AddMinutes(-30), now.AddMinutes(-1), false, "Old", "Expired"),
            // Reboot stale -> dropped
            new("reboot", null, null, boot.AddMinutes(-5), null, true, "BeforeBoot", "Stale"),
            // Duplicate (Group, Tag) -> keep newer
            new("dup1", "t1", "g1", now.AddMinutes(-10), now.AddHours(1), false, "First", "OldBody"),
            new("dup2", "t1", "g1", now.AddMinutes(-2), now.AddHours(1), false, "Updated", "NewBody"),
            // 5 more distinct items -> total active = 6, display items capped at 5
            new("m1", null, null, now.AddMinutes(-1), now.AddMinutes(20), false, "T1", "B1"),
            new("m2", null, null, now.AddMinutes(-3), null, false, "T2", "B2"),
            new("m3", null, null, now.AddMinutes(-4), null, false, "T3", "B3"),
            new("m4", null, null, now.AddMinutes(-5), null, false, "T4", "B4"),
            new("m5", null, null, now.AddMinutes(-6), null, false, "T5", "B5"),
        };

        var snapshot = ToastNotificationPolicy.BuildSnapshot("QQ", items, now, boot);

        Assert.Equal("QQ", snapshot.AppIdentity);
        Assert.Equal(6, snapshot.TotalCount);
        Assert.Equal(5, snapshot.Items.Count);
        Assert.Equal("T1", snapshot.Items[0].Title);
        Assert.Equal("Updated", snapshot.Items[1].Title);
        Assert.Equal(now.AddMinutes(20), snapshot.NextExpiryUtc);
    }

    [Theory]
    [InlineData(1, 1, false)]
    [InlineData(2, 1, false)]
    [InlineData(4, 1, false)]
    [InlineData(1, 2, false)]
    [InlineData(1, 4, false)]
    [InlineData(2, 2, true)]
    [InlineData(3, 2, true)]
    [InlineData(4, 2, true)]
    [InlineData(2, 3, true)]
    [InlineData(4, 4, true)]
    public void CanShowSummaryCard_RequiresBothDimensionsAtLeastTwo(int cols, int rows, bool expected)
    {
        Assert.Equal(expected, ToastNotificationPolicy.CanShowSummaryCard(new GridSize(cols, rows)));
    }

    [Fact]
    public void RelativeTime_ClassifiesBucketsAccurately()
    {
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(new ToastRelativeTimeParts(ToastRelativeTimeUnit.JustNow, 0),
            ToastNotificationPolicy.GetRelativeTime(now.AddSeconds(-40), now));
        Assert.Equal(new ToastRelativeTimeParts(ToastRelativeTimeUnit.Minutes, 5),
            ToastNotificationPolicy.GetRelativeTime(now.AddMinutes(-5), now));
        Assert.Equal(new ToastRelativeTimeParts(ToastRelativeTimeUnit.Hours, 3),
            ToastNotificationPolicy.GetRelativeTime(now.AddHours(-3), now));
        Assert.Equal(new ToastRelativeTimeParts(ToastRelativeTimeUnit.Yesterday, 1),
            ToastNotificationPolicy.GetRelativeTime(now.AddHours(-30), now));
        Assert.Equal(new ToastRelativeTimeParts(ToastRelativeTimeUnit.Days, 4),
            ToastNotificationPolicy.GetRelativeTime(now.AddDays(-4), now));
    }

    [Fact]
    public void IdentityMatcher_CollectsOfficialAumidAndExeReverseMatches()
    {
        var startMenu = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\Program Files\Tencent\QQNT\QQ.exe"] = "QQ",
        };
        var registry = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\Program Files\Antigravity\Antigravity.exe"] = "electron.app.Antigravity",
        };

        var qqKeys = ToastIdentityMatcher.CollectCandidateKeys(
            @"C:\Program Files\Tencent\QQNT\QQ.exe",
            @"C:\Program Files\Tencent\QQNT\QQ.exe",
            explicitShortcutAumid: null,
            startMenuExeToAumid: startMenu,
            registryExeToAumid: registry);
        Assert.Equal(["QQ", @"C:\Program Files\Tencent\QQNT\QQ.exe"], qqKeys);

        var uwpKeys = ToastIdentityMatcher.CollectCandidateKeys(
            @"shell:AppsFolder\Microsoft.WindowsAlarms_8wekyb3d8bbwe!App",
            null,
            null);
        Assert.Equal(["Microsoft.WindowsAlarms_8wekyb3d8bbwe!App"], uwpKeys);

        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["{6D809377-6AF0-444B-8957-A3773F02200E}"] = @"C:\Program Files",
        };
        Assert.Equal(@"C:\Program Files\Tencent\QQNT\QQ.exe",
            ToastIdentityMatcher.ExpandKnownFolderPrimaryId(
                @"{6D809377-6AF0-444B-8957-A3773F02200E}\Tencent\QQNT\QQ.exe", known));
    }

    [Fact]
    public void WallSettingsAndWallPackage_PersistNotificationPreferencesWithoutPromptFlag()
    {
        var defaults = new WallSettings();
        Assert.False(defaults.SystemNotificationsEnabled);
        Assert.True(defaults.ShowNotificationBadges);
        Assert.True(defaults.ShowNotificationSummaries);
        Assert.False(defaults.SystemNotificationPromptDismissed);

        var custom = defaults with
        {
            SystemNotificationsEnabled = true,
            ShowNotificationBadges = false,
            ShowNotificationSummaries = true,
            SystemNotificationPromptDismissed = true,
        };
        var bytes = WallPackageSettings.Write(custom);
        var json = System.Text.Encoding.UTF8.GetString(bytes);
        Assert.Contains("\"systemNotificationsEnabled\":true", json);
        Assert.Contains("\"showNotificationBadges\":false", json);
        Assert.Contains("\"showNotificationSummaries\":true", json);
        Assert.DoesNotContain("systemNotificationPromptDismissed", json, StringComparison.OrdinalIgnoreCase);

        var applied = WallPackageSettings.Apply(bytes, defaults, out _, out _);
        Assert.True(applied.SystemNotificationsEnabled);
        Assert.False(applied.ShowNotificationBadges);
        Assert.True(applied.ShowNotificationSummaries);
        Assert.False(applied.SystemNotificationPromptDismissed);
    }

    [Fact]
    public void TileMember_NotificationsMuted_DetectsChangeAndRoundTripsPackage()
    {
        var original = new TileMember
        {
            Id = "tile-1",
            LocalBounds = new GridRect(0, 0, 2, 2),
            TargetInput = @"C:\Apps\QQ.exe",
        };
        var muted = original with { NotificationsMuted = true };

        Assert.False(original.NotificationsMuted);
        Assert.True(MemberPresentationRules.HasUserPropertyChanges(original, muted));

        var exportedMuted = WallPackageMember.FromMember(muted);
        Assert.True(exportedMuted.NotificationsMuted);
        var restoredMuted = Assert.IsType<TileMember>(exportedMuted.ToMember());
        Assert.True(restoredMuted.NotificationsMuted);

        var exportedDefault = WallPackageMember.FromMember(original);
        Assert.False(exportedDefault.NotificationsMuted);
        var restoredDefault = Assert.IsType<TileMember>(exportedDefault.ToMember());
        Assert.False(restoredDefault.NotificationsMuted);
    }
}
