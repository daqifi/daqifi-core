using Daqifi.Core.Device;
using Xunit;

namespace Daqifi.Core.Tests.Device;

public class DeviceTypeExtensionsTests
{
    [Theory]
    [InlineData(DeviceType.Nyquist1, "Nyquist 1")]
    [InlineData(DeviceType.Nyquist2, "Nyquist 2")]
    [InlineData(DeviceType.Nyquist3, "Nyquist 3")]
    public void GetProductName_KnownType_IsTheFirmwareSpelling(DeviceType type, string expected)
    {
        Assert.Equal(expected, type.GetProductName());
    }

    [Theory]
    [InlineData(DeviceType.Unknown)]
    [InlineData((DeviceType)99)]
    public void GetProductName_UnknownOrUndefinedType_IsNull(DeviceType type)
    {
        Assert.Null(type.GetProductName());
    }

    [Fact]
    public void GetProductName_EveryDefinedTypeButUnknown_HasAProductName()
    {
        // A device type added later without a product name would show as nothing in a client.
        foreach (var type in Enum.GetValues<DeviceType>())
        {
            if (type != DeviceType.Unknown)
            {
                Assert.False(string.IsNullOrWhiteSpace(type.GetProductName()), $"{type} has no product name");
            }
        }
    }
}
