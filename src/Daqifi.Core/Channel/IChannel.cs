using Daqifi.Core.Channel.Internal;

namespace Daqifi.Core.Channel;

/// <summary>
/// Represents a channel on a DAQiFi device.
/// </summary>
public interface IChannel
{
    /// <summary>
    /// Gets the channel number/index.
    /// </summary>
    int ChannelNumber { get; }

    /// <summary>
    /// Gets or sets the channel name.
    /// </summary>
    /// <remarks>
    /// A client can rename a channel, so this is not always the pin name. Use
    /// <see cref="PhysicalName"/> for the pin name.
    /// </remarks>
    string Name { get; set; }

    /// <summary>
    /// Gets the name of the channel's pin, from its <see cref="Type"/> and
    /// <see cref="ChannelNumber"/>: <c>AI5</c> for analog input 5, <c>DIO3</c> for digital channel 3,
    /// <c>AO0</c> for analog output 0. A change to <see cref="Name"/> does not change it.
    /// </summary>
    /// <remarks>
    /// This is the name a channel has when Core populates it from the device, and the name the
    /// export sources write. The default implementation calculates it, so implementations written
    /// before this property existed keep compiling and give the same value.
    /// </remarks>
    string PhysicalName => ChannelNaming.PhysicalName(Type, ChannelNumber);

    /// <summary>
    /// Gets whether the channel is enabled.
    /// </summary>
    /// <remarks>
    /// Use <c>IStreamingDevice.EnableChannel</c> and its siblings to change it. There is no setter,
    /// for the reason <see cref="Direction"/> gives: the stream decoder picks channels by this, so
    /// moving it without telling the device attributes readings to the wrong channel.
    /// </remarks>
    bool IsEnabled { get; }

    /// <summary>
    /// Gets the channel type. See <see cref="ChannelType"/> (Analog, Digital, or AnalogOutput).
    /// </summary>
    ChannelType Type { get; }

    /// <summary>
    /// Gets the channel direction (Input or Output).
    /// </summary>
    /// <remarks>
    /// On a digital channel this tracks the direction the <i>device</i> reports, resynced from
    /// every status message, so it stays right across a reconnect even though the pin's direction
    /// persists on the board and nothing in Core's init sequence resets it (#685). Use
    /// <c>IStreamingDevice.SetDioDirection</c> to change it. There is no setter: one could only
    /// move Core's view without moving the pin, and code that checked this before commanding the
    /// pin would then skip the command.
    /// </remarks>
    ChannelDirection Direction { get; }

    /// <summary>
    /// Gets the most recent data sample received on this channel.
    /// </summary>
    IDataSample? ActiveSample { get; }

    /// <summary>
    /// Event raised when a new sample is received on this channel.
    /// </summary>
    /// <remarks>
    /// A handler that throws on a streamed sample affects nobody else: the other handlers of this
    /// channel, the other channels, and everything else that reads the stream still get every sample
    /// of that frame, the one it threw on included. The frame is then counted once in
    /// <c>DaqifiStreamingDevice.DecodeFailureCount</c> and the first exception is reported through
    /// <c>ErrorOccurred</c> with the source <c>StreamDecode</c>, throttled as described there.
    /// </remarks>
    event EventHandler<SampleReceivedEventArgs>? SampleReceived;
}
