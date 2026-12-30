using Daqifi.Core.Communication.Transport;
using Microsoft.Extensions.Logging;

namespace Daqifi.Core.Device;

/// <summary>
/// Configuration options for device connection behavior.
/// </summary>
public class DeviceConnectionOptions
{
    /// <summary>
    /// The name a device gets when the caller gives it none. An export whose source names no
    /// device uses the same name, so a live recording and an SD-card export of one device agree.
    /// </summary>
    public const string DefaultDeviceName = "DAQiFi Device";

    /// <summary>
    /// Gets or sets the device name. Default is <see cref="DefaultDeviceName"/>.
    /// </summary>
    public string DeviceName { get; set; } = DefaultDeviceName;

    /// <summary>
    /// Gets or sets the connection retry options for transport-level retry behavior.
    /// Default is null, which makes one attempt with no retry
    /// (<see cref="ConnectionRetryOptions.NoRetry"/>).
    /// </summary>
    public ConnectionRetryOptions? ConnectionRetry { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to run device initialization after connection.
    /// When true, <see cref="DaqifiDevice.InitializeAsync"/> is called after connecting.
    /// Default is true.
    /// </summary>
    public bool InitializeDevice { get; set; } = true;

    /// <summary>
    /// Gets or sets the nonzero numeric firmware serial that the device must report before
    /// initialization may change its state. The default, <c>null</c>, skips the check.
    /// </summary>
    /// <remarks>
    /// On the same open transport, initialization asks only <c>SYSTem:SYSInfoPB?</c>, and
    /// <c>*IDN?</c> when that is not answered, until it can confirm the serial. A missing or
    /// different serial in the answer raises
    /// <see cref="DeviceIdentityMismatchException"/>. No answer within the channel population
    /// timeout raises <see cref="DeviceIdentityTimeoutException"/>. The normal wait for channels has a
    /// separate budget of the same duration. The check also runs on later initializations.
    /// With <see cref="InitializeDevice"/> set to <c>false</c>, the connection is unverified
    /// until the caller awaits <see cref="DaqifiDevice.InitializeAsync"/>. Do not issue
    /// commands before that call succeeds.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">Zero means no serial was reported.</exception>
    public ulong? ExpectedSerialNumber
    {
        get => _expectedSerialNumber;
        set
        {
            ThrowIfNotASerialNumber(value);
            _expectedSerialNumber = value;
        }
    }

    private ulong? _expectedSerialNumber;

    /// <summary>Refuses the 0 that firmware sends when it has no serial number.</summary>
    internal static void ThrowIfNotASerialNumber(ulong? value)
    {
        if (value == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "An expected serial number must be nonzero.");
        }
    }

    /// <summary>
    /// Gets or sets the maximum time device initialization waits for the device to report its
    /// channel configuration before failing with a <see cref="TimeoutException"/>.
    /// Only applies when <see cref="InitializeDevice"/> is true. Must be positive; a non-positive
    /// value causes initialization (and the connecting call) to throw
    /// <see cref="ArgumentOutOfRangeException"/>. Default is 8 seconds.
    /// </summary>
    public TimeSpan ChannelPopulationTimeout { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Gets or sets a value indicating whether initialization must leave a stream that is already
    /// running on the device untouched. Default is <c>false</c>, which preserves the historical
    /// behavior: connecting takes control of the device and stops whatever it was streaming.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Streaming is a single global device state — one acquisition, one destination interface — so
    /// the default initialization sequence deliberately clears it, which is right for the usual
    /// single-session case (it also clears a stream orphaned by a crashed session). When a second
    /// session connects to a device another session is already streaming, that same sequence
    /// silently ends the first session's acquisition.
    /// </para>
    /// <para>
    /// Set this to <c>true</c> for a secondary "observe" connection. Initialization then omits every
    /// command that halts or re-routes the device's stream, and only queries the device for its
    /// identity and channel configuration. See
    /// <see cref="DaqifiDevice.PreserveActiveStream"/> for exactly which commands are skipped and
    /// what the resulting session can and cannot do.
    /// </para>
    /// <para>
    /// This only protects against <em>this</em> library's connect sequence. Two processes can still
    /// fight over one device; within a process, route connections through
    /// <see cref="DaqifiDeviceRegistry"/> so the same physical unit is not opened twice at all.
    /// </para>
    /// </remarks>
    public bool PreserveActiveStream { get; set; }

    /// <summary>
    /// Gets or sets how long the link must be quiet before the device sends a keep-alive query, so
    /// the firmware does not close the console for inactivity. <c>null</c>, the default, uses the
    /// transport's default: 60 seconds on WiFi (TCP), off on serial. <see cref="TimeSpan.Zero"/>
    /// turns the keep-alive off.
    /// </summary>
    /// <remarks>
    /// The firmware closes a TCP console that has received nothing for 300 s. See
    /// <see cref="DaqifiStreamingDevice.ConsoleKeepAliveInterval"/> for when a keep-alive is sent
    /// and when it is not. A negative value, or one longer than <see cref="int.MaxValue"/>
    /// milliseconds, makes the connecting call throw <see cref="ArgumentOutOfRangeException"/>.
    /// </remarks>
    public TimeSpan? ConsoleKeepAliveInterval { get; set; }

    /// <summary>
    /// Optional logger the constructed device routes its diagnostics through (bad calibration/
    /// resolution warnings, SCPI text-exchange timing). When null, the device uses a no-op logger.
    /// </summary>
    public ILogger? Logger { get; set; }

    /// <summary>
    /// Creates a default configuration: one connection attempt with no retry, and device
    /// initialization enabled.
    /// </summary>
    public static DeviceConnectionOptions Default => new();

    /// <summary>
    /// Creates a configuration that finds out quickly whether a connection works: up to three
    /// attempts, with a short timeout and short delays between them.
    /// Uses <see cref="ConnectionRetryOptions.Fast"/> for transport retry behavior.
    /// </summary>
    public static DeviceConnectionOptions Fast => new()
    {
        ConnectionRetry = ConnectionRetryOptions.Fast
    };

    /// <summary>
    /// Creates a configuration optimized for slow or unreliable connections.
    /// Uses <see cref="ConnectionRetryOptions.Resilient"/> for transport retry behavior.
    /// </summary>
    public static DeviceConnectionOptions Resilient => new()
    {
        ConnectionRetry = ConnectionRetryOptions.Resilient
    };

    /// <summary>
    /// Creates a configuration for a secondary session that must not disturb a stream another
    /// session may already be running on the device. Sets <see cref="PreserveActiveStream"/>.
    /// </summary>
    public static DeviceConnectionOptions Observing => new()
    {
        PreserveActiveStream = true
    };
}
