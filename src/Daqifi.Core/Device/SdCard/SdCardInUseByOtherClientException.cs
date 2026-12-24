namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Thrown when an SD card operation is refused because another program streams or records on the
/// device. Nothing on the device was changed.
/// </summary>
/// <remarks>
/// The device has one stream, and each operation on the card has to stop it first. To do that on
/// purpose, call <see cref="DaqifiStreamingDevice.StopStreamingAsync"/>, which stops the device
/// whoever started it, and then do the operation again.
/// </remarks>
public class SdCardInUseByOtherClientException : SdCardBusyException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SdCardInUseByOtherClientException"/> class.
    /// </summary>
    public SdCardInUseByOtherClientException()
        : base("Another program is streaming or recording on this device, and this SD card operation "
            + "would end that. Nothing was changed. Let it end, or stop it in that program, then try again.")
    {
    }
}
