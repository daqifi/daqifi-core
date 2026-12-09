using Daqifi.Core.Channel;
using System;
using System.Collections.Generic;

namespace Daqifi.Core.Device;

/// <summary>
/// Carries one stream frame that <see cref="DaqifiStreamingDevice"/> has decoded: its time, every
/// sample Core published from it, and the device health Core knows at that moment.
/// </summary>
/// <remarks>
/// A frame becomes one <see cref="IChannel.SampleReceived"/> event per enabled channel, and nothing
/// in those events says which one is the last of a frame. This is that signal, so a consumer that
/// builds one record per time point does not have to predict how many samples Core will publish.
/// </remarks>
public sealed class StreamFrameDecodedEventArgs : EventArgs
{
    /// <summary>
    /// Gets the host time Core reconstructed for the frame. Every sample in
    /// <see cref="Samples"/> carries this same time.
    /// </summary>
    public DateTime Timestamp { get; }

    /// <summary>
    /// Gets the raw device tick counter value the frame carried.
    /// </summary>
    public uint DeviceTimestamp { get; }

    /// <summary>
    /// Gets the samples Core published from the frame, in the order it raised
    /// <see cref="IChannel.SampleReceived"/> for them: the analog channels in channel order, then
    /// the digital ones. Empty when no enabled channel had a value in the frame.
    /// </summary>
    public IReadOnlyList<LiveSample> Samples { get; }

    /// <summary>
    /// Gets the device health Core knows when the frame is decoded: the device's
    /// <see cref="DeviceMetadata.Health"/>.
    /// </summary>
    /// <remarks>
    /// Stream frames do not carry health, so this is the reading from the last status message, and
    /// it does not change from frame to frame until a status message brings a new one (see
    /// <see cref="DeviceHealth"/> and <see cref="DaqifiDevice.RefreshDeviceStatusAsync"/>).
    /// </remarks>
    public DeviceHealth Health { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamFrameDecodedEventArgs"/> class.
    /// </summary>
    /// <param name="timestamp">The host time reconstructed for the frame.</param>
    /// <param name="deviceTimestamp">The frame's raw device tick counter value.</param>
    /// <param name="samples">The samples published from the frame.</param>
    /// <param name="health">The device health known when the frame was decoded.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="samples"/> or <paramref name="health"/> is <see langword="null"/>.
    /// </exception>
    public StreamFrameDecodedEventArgs(
        DateTime timestamp,
        uint deviceTimestamp,
        IReadOnlyList<LiveSample> samples,
        DeviceHealth health)
    {
        Timestamp = timestamp;
        DeviceTimestamp = deviceTimestamp;
        Samples = samples ?? throw new ArgumentNullException(nameof(samples));
        Health = health ?? throw new ArgumentNullException(nameof(health));
    }
}
