using System.Net;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;

namespace Daqifi.Core.Tests.Device.Discovery;

public class DeviceInfoTests
{
    [Fact]
    public void DeviceInfo_WiFiDevice_FormatsToStringCorrectly()
    {
        // Arrange
        var deviceInfo = new DeviceInfo
        {
            Name = "NYQUIST",
            SerialNumber = "12345",
            IpAddress = IPAddress.Parse("192.168.1.100"),
            Port = 9760,
            ConnectionType = ConnectionType.Wifi
        };

        // Act
        var result = deviceInfo.ToString();

        // Assert
        Assert.Contains("NYQUIST", result);
        Assert.Contains("192.168.1.100", result);
        Assert.Contains("9760", result);
        Assert.Contains("12345", result);
    }

    [Fact]
    public void DeviceInfo_SerialDevice_FormatsToStringCorrectly()
    {
        // Arrange
        var deviceInfo = new DeviceInfo
        {
            Name = "DAQiFi",
            SerialNumber = "67890",
            PortName = "COM3",
            ConnectionType = ConnectionType.Serial
        };

        // Act
        var result = deviceInfo.ToString();

        // Assert
        Assert.Contains("DAQiFi", result);
        Assert.Contains("COM3", result);
        Assert.Contains("67890", result);
    }

    [Fact]
    public void DeviceInfo_HidDevice_FormatsToStringCorrectly()
    {
        // Arrange
        var deviceInfo = new DeviceInfo
        {
            Name = "DAQiFi Bootloader",
            SerialNumber = "11111",
            ConnectionType = ConnectionType.Hid
        };

        // Act
        var result = deviceInfo.ToString();

        // Assert
        Assert.Contains("DAQiFi Bootloader", result);
        Assert.Contains("HID", result);
        Assert.Contains("11111", result);
    }

    [Fact]
    public void DeviceInfo_DefaultValues_AreSetCorrectly()
    {
        // Arrange & Act
        var deviceInfo = new DeviceInfo();

        // Assert
        Assert.Equal(string.Empty, deviceInfo.Name);
        Assert.Equal(string.Empty, deviceInfo.SerialNumber);
        Assert.Equal(string.Empty, deviceInfo.FirmwareVersion);
        Assert.Equal(DeviceType.Unknown, deviceInfo.Type);
        Assert.Equal(ConnectionType.Unknown, deviceInfo.ConnectionType);
        Assert.True(deviceInfo.IsPowerOn); // Default should be true
        Assert.Null(deviceInfo.LocalInterfaceAddress); // Default should be null
        Assert.Null(deviceInfo.LocationKey); // Default should be null
    }

    [Fact]
    public void DeviceInfo_With_LeavesTheOriginalUnchanged()
    {
        var original = new DeviceInfo { SerialNumber = "SN1", PortName = "COM3" };

        var moved = original with { PortName = "COM7" };

        Assert.Equal("COM3", original.PortName);
        Assert.Equal("COM7", moved.PortName);
        Assert.Equal("SN1", moved.SerialNumber);
        Assert.NotEqual(original, moved);
        Assert.Equal(original, moved with { PortName = "COM3" });
    }

    [Fact]
    public void IDeviceInfo_ImplementationWrittenBeforeFriendlyName_ReportsNull()
    {
        // Issue #1092 added FriendlyName, PartNumber and HostName with default implementations,
        // so an IDeviceInfo written before them still compiles and reports "no value".
        IDeviceInfo legacy = new LegacyDeviceInfo();

        Assert.Null(legacy.FriendlyName);
        Assert.Null(legacy.PartNumber);
        Assert.Null(legacy.HostName);
    }

    private sealed class LegacyDeviceInfo : IDeviceInfo
    {
        public string Name => "legacy";
        public string SerialNumber => "SN";
        public string FirmwareVersion => string.Empty;
        public IPAddress? IpAddress => null;
        public string? MacAddress => null;
        public int? Port => null;
        public IPAddress? LocalInterfaceAddress => null;
        public DeviceType Type => DeviceType.Unknown;
        public bool IsPowerOn => true;
        public ConnectionType ConnectionType => ConnectionType.Serial;
        public string? PortName => "COM3";
        public string? DevicePath => null;
        public string? LocationKey => null;
    }
}
