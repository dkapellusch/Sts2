using STS2Mobile.Patches;
using Xunit;

namespace STS2Mobile.Tests;

public class LocaleTests
{
    [Theory]
    [InlineData("en_US", "en-US")]
    [InlineData("en_US_#u-ms-metric", "en-US")]
    [InlineData("de-DE-u-mu-celsius", "de-DE")]
    [InlineData("zh_CN_#Hans", "zh-Hans-CN")]
    [InlineData("zh_HK_#Hant", "zh-Hant-HK")]
    [InlineData("zh_HK_#Hant-u-fw-mon", "zh-Hant-HK")]
    [InlineData("", "")]
    public void Android_locales_become_valid_culture_names(string raw, string expected) =>
        Assert.Equal(expected, PlatformPatches.SanitizeLocale(raw));
}
