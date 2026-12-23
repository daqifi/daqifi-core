namespace Daqifi.Core.Channel.Internal;

/// <summary>
/// Raises <see cref="IChannel.SampleReceived"/> for a streamed sample, one subscriber at a time, so
/// one that throws costs neither the subscribers after it nor the rest of the frame their samples
/// (issue #1305).
/// </summary>
/// <remarks>
/// Runs once per enabled channel per frame, so it allocates only the event arguments, and those only
/// for a channel somebody listens to: <see cref="Delegate.EnumerateInvocationList"/> walks the
/// subscribers without copying them.
/// </remarks>
internal static class SampleReceivedEvent
{
    /// <summary>Calls every subscriber in order.</summary>
    /// <param name="handler">The channel's event, or <see langword="null"/> when nobody listens.</param>
    /// <param name="channel">The channel that raises it.</param>
    /// <param name="sample">The sample to report.</param>
    /// <returns>
    /// The first exception a subscriber threw, for the caller to report, or <see langword="null"/>.
    /// </returns>
    internal static Exception? Raise(
        EventHandler<SampleReceivedEventArgs>? handler, IChannel channel, IDataSample sample)
    {
        if (handler is null)
        {
            return null;
        }

        var args = new SampleReceivedEventArgs(channel, sample);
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
