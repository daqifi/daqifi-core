namespace Daqifi.Core.Device;

/// <summary>
/// Reports that the connected device did not confirm the required identity.
/// </summary>
/// <remarks>
/// Thrown by initialization when <see cref="DeviceConnectionOptions.ExpectedSerialNumber"/>
/// is set and the reported serial is missing or different. During a background reconnect,
/// including a failed <see cref="ReconnectOptions.RequireSameIdentity"/> check, it arrives as
/// <see cref="ReconnectAttemptEventArgs.PreviousError"/> on the next attempt, and as
/// <see cref="ReconnectFailedEventArgs.LastError"/> if it ended the final one.
/// <see cref="DaqifiDeviceException.RawDeviceResponse"/> is always empty here.
/// </remarks>
public class DeviceIdentityMismatchException : DaqifiDeviceException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="DeviceIdentityMismatchException"/> class.
    /// </summary>
    /// <param name="deviceName">The device whose session was being restored.</param>
    /// <param name="expectedIdentity">The identity the session had when the connection dropped.</param>
    /// <param name="actualIdentity">The identity the device that answered reported.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="expectedIdentity"/> or <paramref name="actualIdentity"/> is <c>null</c>.
    /// </exception>
    public DeviceIdentityMismatchException(
        string deviceName,
        DeviceIdentity expectedIdentity,
        DeviceIdentity actualIdentity)
        : base(BuildMessage(deviceName, expectedIdentity, actualIdentity))
    {
        DeviceName = deviceName;
        ExpectedIdentity = expectedIdentity;
        ActualIdentity = actualIdentity;
    }

    internal DeviceIdentityMismatchException(string deviceName, string expectedSerial, DeviceIdentity actual)
        : base($"Device '{deviceName}' did not confirm the expected serial number {expectedSerial} "
            + $"(reported {actual}). Initialization was refused.")
    {
        DeviceName = deviceName;
        ExpectedIdentity = DeviceIdentity.Create(expectedSerial);
        ActualIdentity = actual;
    }

    /// <summary>Gets the name of the device being connected.</summary>
    public string DeviceName { get; }

    /// <summary>
    /// Gets the identity required by the connection or reconnect. <see cref="DeviceIdentity.IsEmpty"/>
    /// when it was never known.
    /// </summary>
    public DeviceIdentity ExpectedIdentity { get; }

    /// <summary>
    /// Gets the identity the device that answered reported. <see cref="DeviceIdentity.IsEmpty"/>
    /// when it reported none.
    /// </summary>
    public DeviceIdentity ActualIdentity { get; }

    private static string BuildMessage(string deviceName, DeviceIdentity expected, DeviceIdentity actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);

        if (expected.IsEmpty)
        {
            return $"Device '{deviceName}' was not reconnected: its identity before the drop is not known, "
                + $"so the device that answered ({actual}) cannot be confirmed to be the same unit.";
        }

        return $"Device '{deviceName}' was not reconnected: the device that answered ({actual}) "
            + $"is not the one that was lost ({expected}).";
    }
}
