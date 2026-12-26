namespace Daqifi.Core.Device;

/// <summary>
/// Whose stream a device runs, as <see cref="DaqifiStreamingDevice.GetStreamOwnerAsync"/> finds it.
/// A device has one stream, live or to its SD card, and it obeys a stop from any connection.
/// </summary>
public enum DeviceStreamOwner
{
    /// <summary>
    /// The device did not say whether it streams, or where its stream goes. For firmware that cannot say
    /// the second, a connection that is not initialized gives <see cref="NotSupported"/>.
    /// </summary>
    Unknown = 0,

    /// <summary>The device does not stream.</summary>
    None = 1,

    /// <summary>
    /// The data of the stream comes to this connection, or the device records to its SD card and this
    /// connection started that. The first can be a stream that an earlier connection of this program
    /// left behind.
    /// </summary>
    ThisConnection = 2,

    /// <summary>
    /// The device streams to another connection. A stop would end what another program does.
    /// </summary>
    OtherClient = 3,

    /// <summary>
    /// The device records to its SD card, and this connection did not start that. A stop would end the
    /// recording. Another program can have started it, or this one on an earlier connection.
    /// </summary>
    SdCard = 4,

    /// <summary>
    /// The device answers and streams, but its firmware is too old to say where all of the stream goes.
    /// Firmware before 3.5.0 does not say whether a stream to USB goes to the SD card too. Only a
    /// connection that is not initialized gives this.
    /// </summary>
    NotSupported = 5,
}
