using System.Net;

namespace Daqifi.Core.Device.Discovery;

/// <summary>
/// Interface representing discovered device metadata.
/// </summary>
public interface IDeviceInfo
{
    /// <summary>
    /// Gets display text for the device. Its source depends on the finder: the part number (or the
    /// port name) over USB, the WiFi module's host name over the UDP broadcast, and the friendly name
    /// (or the service-instance name) over mDNS. It is kept for compatibility. To show one name for
    /// one device on every transport, use <see cref="FriendlyName"/> and fall back to
    /// <see cref="Type"/> and <see cref="SerialNumber"/>.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Gets the name the device owner gave the device (the status reply's
    /// <c>friendly_device_name</c>, or the mDNS TXT <c>friendly</c> key), or null when the device
    /// reported none. Every finder that reads it gives the same value for the same device, so it
    /// matches <see cref="DeviceMetadata.FriendlyName"/> after connect.
    /// </summary>
    /// <remarks>
    /// The default implementation returns null, so implementations written before this property
    /// existed keep compiling. <see cref="DeviceInfo"/> overrides it.
    /// </remarks>
    string? FriendlyName => null;

    /// <summary>
    /// Gets the part number the device reported during discovery (for example <c>Nq1</c>), or null
    /// when it reported none. <see cref="Type"/> is the same value parsed into an enum.
    /// </summary>
    /// <remarks>
    /// The default implementation returns null. <see cref="DeviceInfo"/> overrides it.
    /// </remarks>
    string? PartNumber => null;

    /// <summary>
    /// Gets the network host name the device reported during discovery (for example
    /// <c>DAQiFi-95AC</c>), or null when it reported none. Host names are not case-sensitive, and the
    /// mDNS advertisement can give a different case than the broadcast reply, so compare it with
    /// <see cref="System.StringComparison.OrdinalIgnoreCase"/>.
    /// </summary>
    /// <remarks>
    /// The default implementation returns null. <see cref="DeviceInfo"/> overrides it.
    /// </remarks>
    string? HostName => null;

    /// <summary>
    /// Gets the device serial number.
    /// </summary>
    string SerialNumber { get; }

    /// <summary>
    /// Gets the firmware version exactly as the device reported it, or an empty string when it
    /// reported none. Parse it with <see cref="Firmware.FirmwareVersion.TryParse"/> to compare versions.
    /// </summary>
    string FirmwareVersion { get; }

    /// <summary>
    /// Gets the IP address (for network devices).
    /// </summary>
    IPAddress? IpAddress { get; }

    /// <summary>
    /// Gets the MAC address (for network devices).
    /// </summary>
    string? MacAddress { get; }

    /// <summary>
    /// Gets the TCP port (for network devices).
    /// </summary>
    int? Port { get; }

    /// <summary>
    /// Gets the local interface address that discovered this device (for network devices).
    /// Used for binding TCP connections in multi-NIC scenarios.
    /// </summary>
    IPAddress? LocalInterfaceAddress { get; }

    /// <summary>
    /// Gets the device type, from the part number the device reported during discovery
    /// (<see cref="DeviceType.Unknown"/> when it reported none, or one Core does not recognise).
    /// The same enum as <see cref="DeviceMetadata.DeviceType"/> on a connected device.
    /// </summary>
    DeviceType Type { get; }

    /// <summary>
    /// Gets a value indicating whether the device is powered on.
    /// </summary>
    bool IsPowerOn { get; }

    /// <summary>
    /// Gets the connection type (WiFi, Serial, HID).
    /// </summary>
    ConnectionType ConnectionType { get; }

    /// <summary>
    /// Gets the port name (for serial devices).
    /// </summary>
    string? PortName { get; }

    /// <summary>
    /// Gets the device path (for HID devices).
    /// </summary>
    string? DevicePath { get; }

    /// <summary>
    /// Gets the USB physical-location key (e.g. <c>Port_#0001.Hub_#0001</c>), or null if it
    /// could not be resolved. Stable for a given physical USB port across a device's
    /// transitions between transports (e.g. serial app mode ⇄ HID bootloader mode) and
    /// re-enumerations, so it can be used to correlate the same physical unit and disambiguate
    /// multiple identical devices (same VID/PID, no serial number). Core resolves it from the
    /// USB topology during discovery; Windows-only in v1, always null elsewhere.
    /// </summary>
    string? LocationKey { get; }
}

/// <summary>
/// Connection type enumeration.
/// </summary>
public enum ConnectionType
{
    /// <summary>
    /// Unknown connection type.
    /// </summary>
    Unknown,

    /// <summary>
    /// WiFi/TCP connection.
    /// </summary>
    Wifi,

    /// <summary>
    /// Serial/USB connection.
    /// </summary>
    Serial,

    /// <summary>
    /// USB HID connection (bootloader mode).
    /// </summary>
    Hid
}
