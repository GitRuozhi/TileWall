using TileWall.Core.Components;
using Xunit;

namespace TileWall.Core.Tests.Components;

public sealed class WallSearchTextTests
{
    [Theory]
    [InlineData("计算器", true)]
    [InlineData("ji suan qi", true)]
    [InlineData("JSQ", true)]
    [InlineData("共享", true)]
    [InlineData("gongxiang", true)]
    [InlineData("GX", true)]
    [InlineData("tools", true)]
    [InlineData("jqs", false)]
    [InlineData("共享文件", false)]
    public void MatchesTitlesAndTargetsInTextPinyinAndInitials(string query, bool matches)
    {
        var search = new WallSearchText("计算器", @"C:\Tools\共享\tool.exe");
        Assert.Equal(matches, search.Matches(query, WallSearchText.PhoneticQuery(query)));
    }
}
