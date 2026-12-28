using Daqifi.Core.Device.Diagnostics;

namespace Daqifi.Core.Tests.Device.Diagnostics;

public class LogLevelParserTests
{
    [Fact]
    public void TryParse_ParsesModuleLevelAndCeiling()
    {
        var ok = LogLevelParser.TryParse("STREAM: 2 (ceiling 3)", out var setting);

        Assert.True(ok);
        Assert.Equal("STREAM", setting!.Module);
        Assert.Equal(DeviceLogLevel.Info, setting.Level);
        Assert.Equal(DeviceLogLevel.Debug, setting.Ceiling);
    }

    [Fact]
    public void TryParse_TrimsAndIsCaseInsensitiveOnCeilingKeyword()
    {
        var ok = LogLevelParser.TryParse("  WIFI: 1 (CEILING 3)\r\n", out var setting);

        Assert.True(ok);
        Assert.Equal("WIFI", setting!.Module);
        Assert.Equal(DeviceLogLevel.Error, setting.Level);
        Assert.Equal(DeviceLogLevel.Debug, setting.Ceiling);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a level line")]
    [InlineData("STREAM: 2")]
    [InlineData("**ERROR: -224,\"Illegal parameter value\"")]
    public void TryParse_WhenUnparseable_ReturnsFalse(string line)
    {
        var ok = LogLevelParser.TryParse(line, out var setting);

        Assert.False(ok);
        Assert.Null(setting);
    }

    [Theory]
    // level overflows Int32 (> 2,147,483,647): must fail gracefully, not throw OverflowException.
    [InlineData("STREAM: 99999999999 (ceiling 3)")]
    // ceiling overflows Int32.
    [InlineData("STREAM: 2 (ceiling 99999999999)")]
    // both overflow.
    [InlineData("STREAM: 99999999999 (ceiling 99999999999)")]
    public void TryParse_WhenNumericGroupOverflowsInt32_ReturnsFalseWithoutThrowing(string line)
    {
        var ok = LogLevelParser.TryParse(line, out var setting);

        Assert.False(ok);
        Assert.Null(setting);
    }

    [Fact]
    public void TryParse_ParsesInt32MaxValueBoundary()
    {
        var ok = LogLevelParser.TryParse("STREAM: 2147483647 (ceiling 2147483647)", out var setting);

        Assert.True(ok);
        Assert.Equal((DeviceLogLevel)int.MaxValue, setting!.Level);
        Assert.Equal((DeviceLogLevel)int.MaxValue, setting.Ceiling);
    }
}
