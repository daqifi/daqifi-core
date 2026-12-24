namespace Daqifi.Core.Device;

/// <summary>
/// Whose stream a device runs, as <see cref="DaqifiStreamingDevice.GetStreamOwnerAsync"/> finds it.
/// A device has one stream, live or to its SD card, and it obeys a stop from any connection.
/// </summary>
public enum DeviceStreamOwner
{
    /// <summary>The device did not say whether it streams.</summary>
    Unknown = 0,

    /// <summary>The device does not stream.</summary>
    None = 1,

    /// <summary>
    /// The stream was started on this connection, or its data comes to this connection. The second
    /// can be a stream that an earlier connection of this program left behind.
    /// </summary>
    ThisConnection = 2,

    /// <summary>
    /// The device streams to another connection, or records to its SD card and this connection did
    /// not start that. A stop would end what another program does.
    /// </summary>
    OtherClient = 3,
}
