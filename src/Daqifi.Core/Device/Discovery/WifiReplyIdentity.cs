using System.Globalization;

namespace Daqifi.Core.Device.Discovery;

/// <summary>
/// The parts of a WiFi discovery reply that say which board sent it. A board that did not report its
/// serial number is listed with "0", and one that did not report its MAC address with nothing or with a
/// placeholder. Two boards can send the same such value, so it must not make them one.
/// </summary>
internal static class WifiReplyIdentity
{
    private const string AllZeros = "000000000000";
    private const string AllOnes = "FFFFFFFFFFFF";

    /// <summary>The serial number, or null when the reply has none.</summary>
    internal static string? Serial(IDeviceInfo device) =>
        string.IsNullOrWhiteSpace(device.SerialNumber)
        || (ulong.TryParse(device.SerialNumber, NumberStyles.None, CultureInfo.InvariantCulture, out var serial) && serial == 0)
            ? null
            : device.SerialNumber;

    /// <summary>The MAC address, or null when the reply has none or a placeholder.</summary>
    internal static string? Mac(IDeviceInfo device)
    {
        var digits = device.MacAddress?.Replace("-", "").Replace(":", "");
        return string.IsNullOrWhiteSpace(digits) || digits == AllZeros
            || digits.Equals(AllOnes, StringComparison.OrdinalIgnoreCase)
                ? null
                : device.MacAddress;
    }

    /// <summary>
    /// Whether two replies are from one board: by MAC address, else by serial number, else, when they
    /// have neither in common, by the address they came from.
    /// </summary>
    internal static bool SameBoard(IDeviceInfo a, IDeviceInfo b)
    {
        if (Mac(a) is { } macA && Mac(b) is { } macB)
        {
            return macA.Equals(macB, StringComparison.OrdinalIgnoreCase);
        }

        if (Serial(a) is { } serialA && Serial(b) is { } serialB)
        {
            return serialA.Equals(serialB, StringComparison.OrdinalIgnoreCase);
        }

        return Equals(a.IpAddress, b.IpAddress);
    }
}
