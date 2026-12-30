namespace Daqifi.Core.Device;

/// <summary>
/// Reports that the connected device did not say which unit it is, so it could be another one.
/// </summary>
/// <remarks>
/// <para>
/// Thrown by initialization when <see cref="DaqifiDevice.ExpectedSerialNumber"/> is set and the
/// device answered neither <c>SYSTem:SYSInfoPB?</c> nor <c>*IDN?</c> in time. Nothing but these two
/// queries was sent: a stream or a recording that runs on the device goes on. During a background
/// reconnect it arrives as <see cref="ReconnectAttemptEventArgs.PreviousError"/> on the next
/// attempt, and as <see cref="ReconnectFailedEventArgs.LastError"/> if it ended the final one.
/// </para>
/// <para>
/// This derives from <see cref="TimeoutException"/>, which is what was thrown before, so existing
/// handlers keep working. A device that confirmed its serial number and then reported no channels
/// raises <see cref="ChannelPopulationTimeoutException"/> instead.
/// </para>
/// </remarks>
public class DeviceIdentityTimeoutException : TimeoutException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="DeviceIdentityTimeoutException"/> class.
    /// </summary>
    /// <param name="deviceName">The name of the device being connected.</param>
    /// <param name="expectedIdentity">The identity that the device had to confirm.</param>
    /// <param name="timeout">How long the device had to answer.</param>
    /// <exception cref="ArgumentNullException"><paramref name="expectedIdentity"/> is <c>null</c>.</exception>
    public DeviceIdentityTimeoutException(string deviceName, DeviceIdentity expectedIdentity, TimeSpan timeout)
        : base($"Device '{deviceName}' did not say which board it is within {timeout.TotalSeconds:0.###} s, "
            + "so it could not be identified.")
    {
        ArgumentNullException.ThrowIfNull(expectedIdentity);

        DeviceName = deviceName;
        ExpectedIdentity = expectedIdentity;
    }

    /// <summary>Gets the name of the device being connected.</summary>
    public string DeviceName { get; }

    /// <summary>
    /// Gets the identity that the connection or the reconnect required.
    /// <see cref="DeviceIdentity.IsEmpty"/> when a reconnect never knew it.
    /// </summary>
    public DeviceIdentity ExpectedIdentity { get; }
}
