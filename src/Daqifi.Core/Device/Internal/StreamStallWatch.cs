using System;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.Internal;

/// <summary>What <see cref="StreamStallWatch"/> needs from the device whose stream it watches.</summary>
internal interface IStreamStallHost
{
    /// <summary>The clock every wait and timestamp below is read on.</summary>
    TimeProvider Clock { get; }

    /// <summary>A count that changes whenever the device sends a stream frame.</summary>
    long InboundFrameCount { get; }

    /// <summary>Whether <paramref name="session"/> is still what is recorded and what the device runs.</summary>
    bool IsRunning(StreamingSession session);

    /// <summary>Raises <see cref="DaqifiStreamingDevice.StreamStalled"/>. Does not throw.</summary>
    void RaiseStreamStalled(TimeSpan silentTime);

    /// <summary>Raises <see cref="DaqifiStreamingDevice.StreamResumed"/>. Does not throw.</summary>
    void RaiseStreamResumed(TimeSpan silentTime);
}

/// <summary>
/// Reports a live stream that stops sending frames while its connection stays open, and reports it
/// again when the frames come back (issue #1207). A transport reports only a read or a write that
/// fails, and on a link whose other end went mute nothing fails.
/// </summary>
/// <remarks>
/// One loop for each live stream, from the moment its start went out. It ends by itself within one
/// <see cref="CheckInterval"/> of the session's end, however that ends, so nothing has to stop it.
/// Both events come from that loop, so they are in order.
/// </remarks>
internal sealed class StreamStallWatch(IStreamStallHost host)
{
    /// <summary>How often the loop looks whether frames arrived.</summary>
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The shortest silence that is reported. Longer than a WiFi link that is only slow holds
    /// frames back.
    /// </summary>
    internal static readonly TimeSpan MinimumSilence = TimeSpan.FromSeconds(5);

    /// <summary>A slow stream is silent for this many sample periods before it is reported.</summary>
    internal const int SilentPeriods = 20;

    /// <summary>The loop started last, for tests.</summary>
    internal Task Loop { get; private set; } = Task.CompletedTask;

    /// <summary>Watches <paramref name="session"/>, whose start has just gone out.</summary>
    /// <param name="session">The session. One that is not a live stream is not watched.</param>
    /// <param name="rateHz">The rate it runs at.</param>
    internal void Watch(StreamingSession session, int rateHz)
    {
        if (session.Kind != StreamingSessionKind.LiveStream)
        {
            return;
        }

        var slowStream = TimeSpan.FromSeconds((double)SilentPeriods / Math.Max(1, rateHz));
        var limit = slowStream > MinimumSilence ? slowStream : MinimumSilence;
        var clock = host.Clock;
        var startedAt = clock.GetTimestamp();
        var framesAtStart = host.InboundFrameCount;

        // On the default scheduler, whatever context the caller is on: a loop on a busy UI context
        // would be as late as that context is.
        Loop = Task.Run(() => RunAsync(session, limit, clock, startedAt, framesAtStart));
    }

    private async Task RunAsync(
        StreamingSession session, TimeSpan limit, TimeProvider clock, long quietSince, long framesSeen)
    {
        var stalled = false;
        while (true)
        {
            await Task.Delay(CheckInterval, clock).ConfigureAwait(false);

            // The session is asked last: a stop that lands in between makes the silence count for nothing.
            var frames = host.InboundFrameCount;
            var silentTime = clock.GetElapsedTime(quietSince);
            if (!host.IsRunning(session))
            {
                return;
            }

            if (frames != framesSeen)
            {
                framesSeen = frames;
                quietSince = clock.GetTimestamp();
                if (stalled)
                {
                    stalled = false;
                    host.RaiseStreamResumed(silentTime);
                }
            }
            else if (!stalled && silentTime >= limit)
            {
                stalled = true;
                host.RaiseStreamStalled(silentTime);
            }
        }
    }
}
