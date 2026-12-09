namespace Daqifi.Core.Device;

/// <summary>
/// Extension methods for <see cref="DeviceType"/>.
/// </summary>
public static class DeviceTypeExtensions
{
    /// <summary>
    /// Gets the product name of a device type as the firmware and DAQiFi documents write it, for
    /// example <c>"Nyquist 1"</c> for <see cref="DeviceType.Nyquist1"/>. This is the text the
    /// device writes in the <c>Device:</c> line of an SD-card CSV log.
    /// </summary>
    /// <param name="deviceType">The device type.</param>
    /// <returns>
    /// The product name, or <see langword="null"/> for <see cref="DeviceType.Unknown"/> and for a
    /// value that is not a defined device type. A client can then show a different name, for example
    /// the part number the device reported.
    /// </returns>
    public static string? GetProductName(this DeviceType deviceType) => deviceType switch
    {
        DeviceType.Nyquist1 => "Nyquist 1",
        DeviceType.Nyquist2 => "Nyquist 2",
        DeviceType.Nyquist3 => "Nyquist 3",
        _ => null
    };
}
