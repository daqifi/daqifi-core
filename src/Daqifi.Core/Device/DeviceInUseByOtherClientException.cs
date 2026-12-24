namespace Daqifi.Core.Device;

/// <summary>
/// Thrown when a live start is refused because another client streams or records on the device.
/// </summary>
/// <remarks>
/// The device has one stream. A start during the stream of another client does not fail there: the
/// device starts that stream again with the channels of the other client, and it can send it to this
/// connection. So Core asks first and does not send the start. To take the device over on purpose,
/// call <see cref="DaqifiStreamingDevice.StopStreamingAsync"/>, which stops the device whoever started
/// it, and then start again.
/// </remarks>
public class DeviceInUseByOtherClientException : DeviceCommandFailedException
{
    /// <summary>
    /// Initializes a new instance for a start that was not sent.
    /// </summary>
    /// <param name="command">The start command that was not sent.</param>
    public DeviceInUseByOtherClientException(string command)
        : base(
            command,
            null,
            "Another program streams or records on this device, or it closed and left its stream running. Nothing "
            + "was changed. If no other program uses the device, disconnect and connect again: that stops the "
            + $"stream. If one does, stop it there first, then start again. ('{command}' was not sent.)",
            null)
    {
    }

    /// <summary>
    /// Initializes a new instance for a start that the device refused, or a setting ahead of it,
    /// because another client began to stream in the moment before.
    /// </summary>
    internal DeviceInUseByOtherClientException(string command, int errorCode, string deviceResponse)
        : base(
            command,
            deviceResponse,
            $"Another program is streaming or recording on this device. The device refused '{command}' or a setting "
            + $"for it with SCPI error {errorCode} ({deviceResponse}). Let that program end, or stop it there, then "
            + "start again.",
            null,
            errorCode)
    {
    }
}
