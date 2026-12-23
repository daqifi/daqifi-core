namespace Daqifi.Core.Channel.Internal;

/// <summary>
/// Raises <see cref="IChannel.SampleReceived"/> for a streamed sample, one subscriber at a time, so
/// one that throws costs neither the subscribers after it nor the rest of the frame their samples
/// (issue #1305).
/// </summary>
/// <remarks>
/// Runs once per enabled channel per frame, so it allocates only the event arguments:
/// <see cref="Delegate.EnumerateInvocationList"/> walks the subscribers without copying them. The
/// caller checks for subscribers first, so a channel nobody listens to costs neither the arguments
/// nor this call.
/// </remarks>
internal static class SampleReceivedEvent
{
    /// <summary>Calls every subscriber in order.</summary>
    /// <param name="handler">The channel's event.</param>
    /// <param name="channel">The channel that raises it.</param>
    /// <param name="sample">The sample to report.</param>
    /// <returns>
    /// The first exception a subscriber threw, for the caller to report, or <see langword="null"/>.
    /// </returns>
    internal static Exception? Raise(
        EventHandler<SampleReceivedEventArgs> handler, IChannel channel, IDataSample sample)
    {
        var args = new SampleReceivedEventArgs(channel, sample);

        // The usual case, and worth its own path: walking a list of one costs a few nanoseconds more
        // on every sample.
        if (handler.HasSingleTarget)
        {
            try
            {
                handler(channel, args);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        Exception? firstError = null;
        foreach (var subscriber in Delegate.EnumerateInvocationList(handler))
        {
            try
            {
                subscriber(channel, args);
            }
            catch (Exception ex)
            {
                firstError ??= ex;
            }
        }

        return firstError;
    }
}
