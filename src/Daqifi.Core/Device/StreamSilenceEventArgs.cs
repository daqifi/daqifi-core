using System;

namespace Daqifi.Core.Device;

/// <summary>
/// Says how long a running stream has been silent, for <see cref="DaqifiStreamingDevice.StreamStalled"/>
/// and <see cref="DaqifiStreamingDevice.StreamResumed"/>.
/// </summary>
public sealed class StreamSilenceEventArgs : EventArgs
{
    /// <summary>
    /// Initializes a new instance of the <see cref="StreamSilenceEventArgs"/> class.
    /// </summary>
    /// <param name="silentTime">How long no stream frame arrived.</param>
    public StreamSilenceEventArgs(TimeSpan silentTime)
    {
        SilentTime = silentTime;
    }

    /// <summary>
    /// Gets how long no stream frame arrived, to about one second: since the last frame, or since
    /// the stream was started when no frame has arrived yet.
    /// </summary>
    public TimeSpan SilentTime { get; }
}
