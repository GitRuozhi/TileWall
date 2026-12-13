using TileWall.ApplicationModel;
using TileWall.Core.Settings;
using TileWall.Core.Wall;
using Xunit;

namespace TileWall.Core.Tests.Application;

public sealed class LaunchCommandTests
{
    private static LaunchCommand Parse(params string[] arguments)
    {
        Assert.True(LaunchCommand.TryParse(arguments, out var command, out var error), error);
        return command;
    }

    private static string ParseError(params string[] arguments)
    {
        Assert.False(LaunchCommand.TryParse(arguments, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        return error!;
    }

    [Fact]
    public void NoArgumentsDefaultsToShow()
    {
        var command = Parse();
        Assert.Equal(LaunchAction.Show, command.Action);
        Assert.False(command.HasSettings);
        Assert.Null(command.Monitor);
    }

    [Theory]
    [InlineData("--show", "Show")]
    [InlineData("-t", "Background")]
    [InlineData("--tray", "Background")]
    [InlineData("-s", "Settings")]
    [InlineData("--settings", "Settings")]
    [InlineData("-i", "Import")]
    [InlineData("--import", "Import")]
    [InlineData("-e", "Export")]
    [InlineData("--export", "Export")]
    [InlineData("-h", "Help")]
    [InlineData("--help", "Help")]
    [InlineData("-v", "Version")]
    [InlineData("--version", "Version")]
    [InlineData("--lm", "ListMonitors")]
    [InlineData("--list-monitors", "ListMonitors")]
    public void EveryActionFormParses(string argument, string expected)
    {
        Assert.Equal(expected, Parse(argument).Action.ToString());
    }

    [Fact]
    public void ShowHasNoShortForm()
    {
        Assert.Contains("Unknown option", ParseError("-w"));
    }

    [Fact]
    public void MonitorParsesEveryValueForm()
    {
        Assert.Equal("DISPLAY2", Parse("-m", "2").Monitor);
        Assert.Equal("DISPLAY2", Parse("--monitor", "display2").Monitor);
        Assert.Equal("DISPLAY2", Parse("--monitor", "DISPLAY2").Monitor);
        Assert.Equal("primary", Parse("--monitor", "primary").Monitor);
        Assert.Equal("cursor", Parse("--monitor", "cursor").Monitor);
        Assert.Equal("all", Parse("--monitor", "all").Monitor);
    }

    [Fact]
    public void MonitorRejectsRawDevicePathAndMagicList()
    {
        Assert.Contains("Invalid monitor", ParseError("--monitor", @"\\.\DISPLAY2"));
        Assert.Contains("Invalid monitor", ParseError("--monitor", "list"));
        Assert.Contains("Invalid monitor", ParseError("--monitor", "0"));
    }

    [Fact]
    public void MonitorOnlyCombinesWithShow()
    {
        Assert.Contains("can only be used", ParseError("--tray", "--monitor", "2"));
        Assert.Contains("can only be used", ParseError("--settings", "--monitor", "2"));
    }

    [Theory]
    [InlineData("--th", "dark", "Dark")]
    [InlineData("--theme", "LIGHT", "Light")]
    [InlineData("--theme", "system", "System")]
    public void ThemeParsesLongAndAlias(string option, string value, string expected)
    {
        Assert.Equal(expected, Parse(option, value).Theme.ToString());
    }

    [Theory]
    [InlineData("acrylic", WallBackgroundMode.Acrylic)]
    [InlineData("mica", WallBackgroundMode.Mica)]
    [InlineData("solid", WallBackgroundMode.SolidColor)]
    [InlineData("custom", WallBackgroundMode.Custom)]
    public void MaterialParsesAllValues(string value, WallBackgroundMode expected)
    {
        Assert.Equal(expected, Parse("--mt", value).Material);
    }

    [Theory]
    [InlineData("win10", WallVisualStyle.Win10)]
    [InlineData("win11", WallVisualStyle.Win11)]
    public void StyleParsesBothValues(string value, WallVisualStyle expected)
    {
        Assert.Equal(expected, Parse("--st", value).Style);
    }

    [Theory]
    [InlineData("en", WallLanguageMode.English)]
    [InlineData("zh", WallLanguageMode.Chinese)]
    [InlineData("ja", WallLanguageMode.Japanese)]
    [InlineData("ko", WallLanguageMode.Korean)]
    [InlineData("de", WallLanguageMode.German)]
    [InlineData("fr", WallLanguageMode.French)]
    [InlineData("es", WallLanguageMode.Spanish)]
    [InlineData("pt", WallLanguageMode.PortugueseBrazilian)]
    [InlineData("ru", WallLanguageMode.Russian)]
    [InlineData("pl", WallLanguageMode.Polish)]
    [InlineData("it", WallLanguageMode.Italian)]
    [InlineData("tr", WallLanguageMode.Turkish)]
    [InlineData("vi", WallLanguageMode.Vietnamese)]
    [InlineData("id", WallLanguageMode.Indonesian)]
    [InlineData("th", WallLanguageMode.Thai)]
    [InlineData("ms", WallLanguageMode.Malay)]
    [InlineData("fil", WallLanguageMode.Filipino)]
    public void EveryPrimaryLanguageSubtagParses(string value, WallLanguageMode expected)
    {
        Assert.Equal(expected, Parse("-l", value).Language);
    }

    [Theory]
    [InlineData("EN-US", WallLanguageMode.English)]
    [InlineData("zh-CN", WallLanguageMode.Chinese)]
    [InlineData("zh-TW", WallLanguageMode.TraditionalChinese)]
    [InlineData("ja-JP", WallLanguageMode.Japanese)]
    [InlineData("fil-PH", WallLanguageMode.Filipino)]
    public void FullLanguageTagsParse(string value, WallLanguageMode expected)
    {
        Assert.Equal(expected, Parse("--lan", value).Language);
    }

    [Fact]
    public void LanguageSystemIsAccepted()
    {
        Assert.Equal(WallLanguageMode.System, Parse("--language", "system").Language);
    }

    [Theory]
    [InlineData("zh-Hant")]
    [InlineData("pt-PT")]
    [InlineData("en-GB")]
    [InlineData("klingon")]
    public void UnsupportedLanguageTagsAreRejected(string value)
    {
        Assert.Contains("Invalid language", ParseError("--language", value));
    }

    [Fact]
    public void BackgroundColorNormalizesHashAndCase()
    {
        Assert.Equal("#84C1BB", Parse("--mt", "solid", "--bgc", "84c1bb").BackgroundColor);
        Assert.Equal("#84C1BB", Parse("--mt", "solid", "--background-color", "#84c1bb").BackgroundColor);
    }

    [Fact]
    public void BackgroundOpacityParsesRange()
    {
        Assert.Equal(0, Parse("--bgo", "0").BackgroundOpacity);
        Assert.Equal(100, Parse("--background-opacity", "100").BackgroundOpacity);
        Assert.Contains("Invalid background opacity", ParseError("--bgo", "101"));
        Assert.Contains("Invalid background opacity", ParseError("--bgo", "-1"));
        Assert.Contains("Invalid background opacity", ParseError("--bgo", "1.5"));
    }

    [Fact]
    public void BackgroundImageResolvesFullPath()
    {
        var path = Path.GetFullPath("wall.png");
        Assert.Equal(path, Parse("--mt", "custom", "--bgi", "wall.png").BackgroundImagePath);
    }

    [Fact]
    public void BackgroundColorRequiresSolid()
    {
        Assert.Contains("requires --material solid", ParseError("--bgc", "84c1bb"));
        Assert.Contains("requires --material solid", ParseError("--mt", "custom", "--bgc", "84c1bb"));
    }

    [Fact]
    public void BackgroundImageRequiresCustom()
    {
        Assert.Contains("requires --material custom", ParseError("--bgi", "wall.png"));
        Assert.Contains("requires --material custom", ParseError("--mt", "solid", "--bgi", "wall.png"));
    }

    [Fact]
    public void BothBackgroundSourcesAreRejected()
    {
        Assert.Contains("at most one background source", ParseError("--mt", "solid", "--bgc", "84c1bb", "--bgi", "wall.png"));
    }

    [Fact]
    public void CombinedSettingsAndActionsParse()
    {
        var command = Parse("-t", "--th", "dark", "--mt", "mica", "--st", "win11", "-l", "zh", "--bgo", "30");
        Assert.Equal(LaunchAction.Background, command.Action);
        Assert.Equal(WallThemeMode.Dark, command.Theme);
        Assert.Equal(WallBackgroundMode.Mica, command.Material);
        Assert.Equal(WallVisualStyle.Win11, command.Style);
        Assert.Equal(WallLanguageMode.Chinese, command.Language);
        Assert.Equal(30, command.BackgroundOpacity);
    }

    [Theory]
    [InlineData("--background")]
    [InlineData("-b")]
    [InlineData("import")]
    [InlineData("export")]
    [InlineData("--monitor")]
    [InlineData("--lang")]
    [InlineData("--dark")]
    [InlineData("--mica")]
    [InlineData("-w10")]
    public void RemovedOrIncompleteFormsAreRejected(string argument)
    {
        Assert.False(LaunchCommand.TryParse([argument], out _, out _));
    }

    [Theory]
    [InlineData("-w")]
    [InlineData("-d")]
    [InlineData("-L")]
    [InlineData("-S")]
    [InlineData("--the")]
    [InlineData("--bg")]
    [InlineData("--l")]
    [InlineData("-m2")]
    [InlineData("-m=2")]
    [InlineData("-si")]
    [InlineData("--show=1")]
    public void NonTableFormsAreRejected(string argument)
    {
        Assert.False(LaunchCommand.TryParse([argument], out _, out _));
    }

    [Fact]
    public void RepeatedActionIsRejected()
    {
        Assert.Contains("only one", ParseError("-s", "--settings"));
        Assert.Contains("only one", ParseError("--show", "--tray"));
    }

    [Fact]
    public void RepeatedOptionIsRejectedEvenWithSameValue()
    {
        Assert.Contains("at most once", ParseError("--th", "dark", "--theme", "dark"));
        Assert.Contains("at most once", ParseError("-m", "2", "--monitor", "2"));
        Assert.Contains("at most once", ParseError("-l", "zh", "--lan", "zh"));
    }

    [Fact]
    public void QueryMustBeAlone()
    {
        Assert.Contains("by itself", ParseError("--help", "--theme", "dark"));
        Assert.Contains("by itself", ParseError("--lm", "--monitor", "2"));
        Assert.Contains("only one", ParseError("--help", "--version"));
    }

    [Fact]
    public void PositionalArgumentsAreRejected()
    {
        Assert.Contains("Unknown argument", ParseError("wall"));
        Assert.Contains("Unknown argument", ParseError("--show", "wall"));
    }

    [Fact]
    public void SingleDashLongFormSuggestsDoubleDash()
    {
        Assert.Contains("Did you mean '--lm'", ParseError("-lm"));
        Assert.Contains("Did you mean '--theme'", ParseError("-theme"));
        Assert.Contains("Did you mean '--bgi'", ParseError("-bgi"));
    }

    [Fact]
    public void DeliveryValidationAcceptsSettingsAndShowMonitor()
    {
        Assert.True(Parse("--show", "--monitor", "2").IsValidForDelivery());
        Assert.True(Parse("--show", "--theme", "dark").IsValidForDelivery());
        Assert.True(Parse("--tray", "--theme", "dark").IsValidForDelivery());
        Assert.True(Parse("--settings").IsValidForDelivery());
        Assert.True(Parse("--show", "--material", "solid", "--bgc", "84c1bb").IsValidForDelivery());
        Assert.True(Parse("--show", "--material", "custom", "--bgi", "wall.png").IsValidForDelivery());
    }

    [Fact]
    public void DeliveryValidationRejectsDirectAndQueryCommands()
    {
        Assert.False(Parse("--show").IsValidForDelivery());
        Assert.False(Parse("--tray").IsValidForDelivery());
        Assert.False(Parse("--help").IsValidForDelivery());
        Assert.False(Parse("--lm").IsValidForDelivery());
    }
}
