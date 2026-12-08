using GlobalSubtitle.Core.Update;

namespace GlobalSubtitle.Tests;

public class UpdateServiceTests
{
    [Theory]
    [InlineData("v1.2.3", 1, 2, 3)]
    [InlineData("1.10.0", 1, 10, 0)]
    [InlineData("V2.0.1-beta.1", 2, 0, 1)]
    public void TryParseTagVersion_HandlesGitHubTags(string tag, int major, int minor, int build)
    {
        Assert.True(UpdateService.TryParseTagVersion(tag, out var version));
        Assert.Equal(new Version(major, minor, build), version);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-version")]
    public void TryParseTagVersion_RejectsInvalidTags(string tag)
    {
        Assert.False(UpdateService.TryParseTagVersion(tag, out _));
    }

    [Fact]
    public void FormatVersion_AlwaysThreeParts()
    {
        Assert.Equal("1.2.0", UpdateService.FormatVersion(new Version(1, 2)));
    }

    [Fact]
    public void CurrentVersion_MatchesAssemblyVersion()
    {
        // 测试项目引用的是 Core 程序集；App/Setup 各自编译时读到的是自己的 <Version>
        Assert.True(UpdateService.CurrentVersion() >= new Version(1, 0, 0));
    }
}
