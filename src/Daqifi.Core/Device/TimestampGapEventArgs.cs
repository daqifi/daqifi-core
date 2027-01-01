using System;

namespace Daqifi.Core.Device;

/// <summary>
/// Carries information about a detected gap in the device's sample stream, raised by
/// <see cref="DaqifiStreamingDevice.GapDetected"/> when the device-clock delta between two
/// consecutive frames indicates missing samples.
/// </summary>
public sealed class TimestampGapEventArgs : EventArgs
{
    /// <summary>
    /// Gets the reconstructed host timestamp of the first frame received after the gap.
    /// </summary>
    public DateTime Timestamp { get; }

    /// <summary>
    /// Gets the device-clock time, in seconds, between the frame before the gap and the frame
    /// that triggered detection — i.e. the duration of the outage.
    /// </summary>
    /// <remarks>
    /// The counter of the device begins again after 2^32 ticks, 102.3 s at 42 MHz. After a longer outage this is the part
    /// that the counter shows, without the whole periods. The timestamps of the samples get those some seconds later. An
    /// outage of about whole periods shows nothing in the counter: it is reported at that later frame, with its full length.
    /// </remarks>
    public double SecondsSincePreviousMessage { get; }

    /// <summary>
    /// Gets the raw device tick counter value of the frame that triggered detection.
    /// </summary>
    public uint DeviceTimestamp { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="TimestampGapEventArgs"/> class.
    /// </summary>
    /// <param name="timestamp">The host timestamp of the first frame after the gap.</param>
    /// <param name="secondsSincePreviousMessage">The device-clock outage duration, in seconds.</param>
    /// <param name="deviceTimestamp">The raw device tick counter value of the triggering frame.</param>
    public TimestampGapEventArgs(DateTime timestamp, double secondsSincePreviousMessage, uint deviceTimestamp)
    {
        Timestamp = timestamp;
        SecondsSincePreviousMessage = secondsSincePreviousMessage;
        DeviceTimestamp = deviceTimestamp;
    }
}
