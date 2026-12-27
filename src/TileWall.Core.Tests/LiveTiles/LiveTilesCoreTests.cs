using System.Text;
using TileWall.Core.Exchange;
using TileWall.Core.Grid;
using TileWall.Core.LiveTiles;
using TileWall.Core.Settings;
using TileWall.Core.Storage;
using TileWall.Core.Wall;
using Xunit;

namespace TileWall.Core.Tests.LiveTiles;

public sealed class LiveTilesCoreTests
{
    [Fact]
    public void ParsesAdaptiveFourSizesWithSubgroupsPeekBackgroundAndDataBinding()
    {
        const string xml = """
            <tile>
              <visual branding="nameAndLogo" displayName="{appName}" baseUri="ms-appx:///Assets/">
                <binding template="TileSmall" hint-textStacking="center">
                  <text hint-style="title" hint-align="center">{temp}</text>
                </binding>
                <binding template="TileMedium" hint-overlay="25">
                  <image src="peek.png" placement="peek" hint-crop="circle" />
                  <image src="bg.jpg" placement="background" />
                  <text hint-style="base" hint-wrap="true" hint-maxLines="2">{city}</text>
                  <text hint-style="captionSubtle">{summary}</text>
                </binding>
                <binding template="TileWide">
                  <group>
                    <subgroup hint-weight="40" hint-textStacking="center">
                      <text hint-style="subheaderNumeral">{temp}</text>
                    </subgroup>
                    <subgroup hint-weight="60">
                      <text hint-style="base">{city}</text>
                      <text hint-style="captionSubtle">{summary}</text>
                    </subgroup>
                  </group>
                </binding>
                <binding template="TileLarge">
                  <image src="hero.png" placement="inline" hint-removeMargin="true" />
                  <text hint-style="subtitle">{city}</text>
                </binding>
              </visual>
            </tile>
            """;
        var data = new Dictionary<string, string>
        {
            ["appName"] = "Sample Weather",
            ["temp"] = "23°",
            ["city"] = "Shanghai",
            ["summary"] = "Partly Cloudy",
        };

        var bindings = LiveTileXmlParser.ParseTileXml(xml, data);
        Assert.Equal(4, bindings.Count);

        var small = Assert.Single(bindings, b => b.Size == LiveTileSize.Small);
        Assert.Equal(LiveTileStacking.Center, small.TextStacking);
        Assert.Equal("Sample Weather", small.DisplayName);
        Assert.Equal(LiveTileBranding.NameAndLogo, small.Branding);
        var smallText = Assert.IsType<LiveTileTextNode>(Assert.Single(small.Children));
        Assert.Equal("23°", smallText.Text);
        Assert.Equal(LiveTileTextStyle.Title, smallText.Style);
        Assert.Equal(LiveTileTextAlign.Center, smallText.Align);

        var medium = Assert.Single(bindings, b => b.Size == LiveTileSize.Medium);
        Assert.Equal(25, medium.Overlay);
        Assert.NotNull(medium.PeekImage);
        Assert.Equal("ms-appx:///Assets/peek.png", medium.PeekImage!.Source);
        Assert.Equal(LiveTileImageCrop.Circle, medium.PeekImage.Crop);
        Assert.NotNull(medium.BackgroundImage);
        Assert.Equal("ms-appx:///Assets/bg.jpg", medium.BackgroundImage!.Source);
        Assert.Equal(2, medium.Children.Count);

        var wide = Assert.Single(bindings, b => b.Size == LiveTileSize.Wide);
        var group = Assert.IsType<LiveTileGroupNode>(Assert.Single(wide.Children));
        Assert.Equal(2, group.Subgroups.Count);
        Assert.Equal(40, group.Subgroups[0].Weight);
        Assert.Equal(60, group.Subgroups[1].Weight);

        var large = Assert.Single(bindings, b => b.Size == LiveTileSize.Large);
        var inlineImage = Assert.IsType<LiveTileImageNode>(large.Children[0]);
        Assert.Equal("ms-appx:///Assets/hero.png", inlineImage.Source);
        Assert.True(inlineImage.RemoveMargin);
    }

    [Fact]
    public void ParsesLegacyPeekAndWideTemplates()
    {
        const string xml = """
            <tile>
              <visual>
                <binding template="TileSquare150x150PeekImageAndText04">
                  <image id="1" src="ms-appx:///Assets/photo.png" alt="Photo" />
                  <text id="1">Breaking News</text>
                  <text id="2">Details here</text>
                </binding>
                <binding template="TileWide310x150ImageAndText01">
                  <image id="1" src="ms-appx:///Assets/banner.png" />
                  <text id="1">Wide Headline</text>
                </binding>
              </visual>
            </tile>
            """;

        var bindings = LiveTileXmlParser.ParseTileXml(xml);
        Assert.Equal(2, bindings.Count);

        var medium = Assert.Single(bindings, b => b.Size == LiveTileSize.Medium);
        Assert.NotNull(medium.PeekImage);
        Assert.Equal("ms-appx:///Assets/photo.png", medium.PeekImage!.Source);
        Assert.Equal(2, medium.Children.Count);

        var wide = Assert.Single(bindings, b => b.Size == LiveTileSize.Wide);
        Assert.NotNull(wide.BackgroundImage);
        Assert.Equal(35, wide.Overlay);
    }

    [Theory]
    [InlineData("<badge value=\"0\"/>", true, null, LiveTileBadgeGlyph.None)]
    [InlineData("<badge value=\"7\"/>", false, "7", LiveTileBadgeGlyph.None)]
    [InlineData("<badge value=\"128\"/>", false, "99+", LiveTileBadgeGlyph.None)]
    [InlineData("<badge value=\"newMessage\"/>", false, null, LiveTileBadgeGlyph.NewMessage)]
    [InlineData("<badge value=\"alert\"/>", false, null, LiveTileBadgeGlyph.Alert)]
    [InlineData("<badge value=\"attention\"/>", false, null, LiveTileBadgeGlyph.Attention)]
    [InlineData("<badge value=\"unknownGlyph\"/>", true, null, LiveTileBadgeGlyph.None)]
    public void ParsesBadgeNumericAndGlyphValues(string xml, bool expectedEmpty, string? expectedNumber, LiveTileBadgeGlyph expectedGlyph)
    {
        var badge = LiveTileXmlParser.ParseBadgeXml(xml);
        Assert.Equal(expectedEmpty, badge.IsEmpty);
        Assert.Equal(expectedNumber, badge.DisplayNumber);
        Assert.Equal(expectedGlyph, badge.Glyph);
    }

    [Fact]
    public void RejectsDtdAndOversizedXmlSafely()
    {
        const string dtdXml = "<!DOCTYPE tile [<!ENTITY xxe SYSTEM \"file:///c:/windows/win.ini\">]><tile><visual><binding template=\"TileMedium\"><text>&xxe;</text></binding></visual></tile>";
        Assert.Empty(LiveTileXmlParser.ParseTileXml(dtdXml));
        Assert.True(LiveTileXmlParser.ParseBadgeXml("<!DOCTYPE badge><badge value=\"5\"/>").IsEmpty);
        Assert.Empty(LiveTileXmlParser.ParseTileXml(new string('a', LiveTileXmlParser.MaxPayloadLength + 10)));
    }

    [Fact]
    public void QueuePolicyCapsAtFiveDeduplicatesByTagAndFiltersExpiry()
    {
        var boot = new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);
        var now = boot.AddHours(2);
        var binding = new LiveTileBinding(LiveTileSize.Medium, null, LiveTileBranding.Name, LiveTileStacking.Top,
            null, null, null, [new LiveTileTextNode("Hello")]);

        var entries = new List<LiveTileQueueEntry>
        {
            new("expired", null, null, now.AddMinutes(-10), now.AddMinutes(-1), false, 1, [binding]),
            new("reboot-stale", null, null, boot.AddMinutes(-5), null, true, 2, [binding]),
            new("dup-old", "tag1", "g1", now.AddMinutes(-5), now.AddHours(1), false, 3, [binding]),
            new("dup-new", "tag1", "g1", now.AddMinutes(-1), now.AddMinutes(30), false, 4, [binding]),
            new("n3", "t3", null, now.AddMinutes(-2), now.AddMinutes(45), false, 5, [binding]),
            new("n4", "t4", null, now.AddMinutes(-3), null, false, 6, [binding]),
            new("n5", "t5", null, now.AddMinutes(-4), null, false, 7, [binding]),
            new("n6", "t6", null, now.AddMinutes(-6), null, false, 8, [binding]),
            new("n7", "t7", null, now.AddMinutes(-7), null, false, 9, [binding]),
        };

        var snap = LiveTileQueuePolicy.BuildSnapshot("Microsoft.BingWeather_8wekyb3d8bbwe!App", entries,
            new LiveTileBadge(3), now, boot);
        Assert.Equal(LiveTileQueuePolicy.MaxQueueSize, snap.Entries.Count);
        Assert.Equal("dup-new", snap.Entries[0].Id);
        Assert.DoesNotContain(snap.Entries, e => e.Id is "expired" or "reboot-stale" or "dup-old" or "n7");
        Assert.Equal(now.AddMinutes(30), snap.NextExpiryUtc);
        Assert.Equal("3", snap.Badge?.DisplayNumber);
    }

    [Fact]
    public void IdentityMatcherOnlyAcceptsFourVerifiedMicrosoftApps()
    {
        var weather = new TileMember { Id = "t1", LocalBounds = new(0, 0, 2, 2), TargetInput = @"shell:AppsFolder\Microsoft.BingWeather_8wekyb3d8bbwe!App" };
        var photos = new TileMember { Id = "t2", LocalBounds = new(0, 0, 2, 2), TargetInput = @"shell:AppsFolder\Microsoft.Windows.Photos_8wekyb3d8bbwe!App" };
        var alarms = new TileMember { Id = "t3", LocalBounds = new(0, 0, 2, 2), TargetInput = @"shell:AppsFolder\Microsoft.WindowsAlarms_8wekyb3d8bbwe!App" };
        var solitaire = new TileMember { Id = "t4", LocalBounds = new(0, 0, 2, 2), TargetInput = @"shell:AppsFolder\Microsoft.MicrosoftSolitaireCollection_8wekyb3d8bbwe!App" };
        var calc = new TileMember { Id = "t5", LocalBounds = new(0, 0, 2, 2), TargetInput = @"shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App" };
        var exe = new TileMember { Id = "t6", LocalBounds = new(0, 0, 2, 2), TargetInput = @"C:\Program Files\Demo\app.exe" };

        Assert.Equal(4, LiveTileIdentityMatcher.SupportedMicrosoftAumids.Count);
        Assert.Single(LiveTileIdentityMatcher.CollectCandidateHandlerIds(weather));
        Assert.Single(LiveTileIdentityMatcher.CollectCandidateHandlerIds(photos));
        Assert.Single(LiveTileIdentityMatcher.CollectCandidateHandlerIds(alarms));
        Assert.Single(LiveTileIdentityMatcher.CollectCandidateHandlerIds(solitaire));
        Assert.Empty(LiveTileIdentityMatcher.CollectCandidateHandlerIds(calc));
        Assert.Empty(LiveTileIdentityMatcher.CollectCandidateHandlerIds(exe));
    }

    [Fact]
    public void SmallTileOnlyMatchesExplicitSmallBinding()
    {
        var medium = new LiveTileBinding(LiveTileSize.Medium, null, LiveTileBranding.Name, LiveTileStacking.Top,
            null, null, null, [new LiveTileTextNode("Med")]);
        Assert.Null(LiveTileSizeRules.SelectBinding([medium], new GridSize(1, 1)));
        Assert.Same(medium, LiveTileSizeRules.SelectBinding([medium], new GridSize(2, 2)));
        Assert.Same(medium, LiveTileSizeRules.SelectBinding([medium], new GridSize(4, 2)));

        // Heterogeneous queue (e.g. Bing Weather): entry 0 is Wide-only, entry 1 has Small.
        var wideOnly = new LiveTileBinding(LiveTileSize.Wide, null, LiveTileBranding.Name, LiveTileStacking.Top,
            null, null, null, [new LiveTileTextNode("Wide")]);
        var small = new LiveTileBinding(LiveTileSize.Small, null, LiveTileBranding.None, LiveTileStacking.Center,
            null, null, null, [new LiveTileTextNode("-6°")]);
        var now = DateTimeOffset.UtcNow;
        var snap = new LiveTileSnapshot("Microsoft.BingWeather_8wekyb3d8bbwe!App",
        [
            new LiveTileQueueEntry("e0", null, null, now, null, false, 2, [wideOnly]),
            new LiveTileQueueEntry("e1", null, null, now.AddMinutes(-1), null, false, 1, [small, medium]),
        ], null);
        Assert.Same(small, snap.SelectBinding(0, new GridSize(1, 1)));
        Assert.Single(snap.SelectMatchingBindings(new GridSize(1, 1)));
        // 2x2 Medium prefers Entry 1's exact Medium binding over Entry 0's Wide-only binding.
        Assert.Same(medium, snap.SelectBinding(0, new GridSize(2, 2)));
        Assert.Same(wideOnly, snap.SelectBinding(0, new GridSize(4, 2)));
    }

    [Fact]
    public void PersistenceDefaultsLiveTilesEnabledAndKeepsAddWindowsTileMenuUncheckedByDefault()
    {
        var doc = WallDocument.Empty(1, 4);
        var jsonBytes = WallJson.Serialize(doc);
        var jsonText = Encoding.UTF8.GetString(jsonBytes);
        Assert.Contains("\"liveTilesEnabled\": true", jsonText);
        Assert.DoesNotContain("liveTileToastFallbackEnabled", jsonText);

        var loaded = WallJson.Deserialize(jsonBytes);
        Assert.True(loaded.Settings.LiveTilesEnabled);
        Assert.False(WallContextMenuMask.IsVisible(loaded.Settings.HiddenWallMenuActions, WallContextMenuActions.AddLiveTileApp));
        Assert.True(WallContextMenuMask.IsVisible(loaded.Settings.HiddenWallMenuActions, WallContextMenuActions.NewTile));

        var enabledMask = WallContextMenuMask.SetVisible(loaded.Settings.HiddenWallMenuActions, WallContextMenuActions.AddLiveTileApp, visible: true);
        Assert.True(WallContextMenuMask.IsVisible(enabledMask, WallContextMenuActions.AddLiveTileApp));
        var disabledMask = WallContextMenuMask.SetVisible(enabledMask, WallContextMenuActions.AddLiveTileApp, visible: false);
        Assert.False(WallContextMenuMask.IsVisible(disabledMask, WallContextMenuActions.AddLiveTileApp));
    }
}
