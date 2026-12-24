using Daqifi.Core.Internal;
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
/// One loop for each live stream, from the moment its start went out. A start that goes out again
/// during the stream belongs to the same stream, so the loop goes on. It ends by itself within one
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

    private readonly Lock _gate = new();

    /// <summary>The stream that the loop started last watches, or <c>null</c> once that loop ended.</summary>
    private WatchedStream? _watched;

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
        var start = new Start(limit, clock.GetTimestamp());

        lock (_gate)
        {
            if (_watched is { } running && ReferenceEquals(running.Session, session))
            {
                running.Restart = start;
                return;
            }

            var watched = new WatchedStream(session);
            var framesAtStart = host.InboundFrameCount;
            _watched = watched;

            // On the default scheduler and without the caller's context: a loop on a busy UI context
            // would be as late as that context is, and one that starts inside an exclusive operation
            // would let the handlers into the device while another operation holds it.
            Loop = CallerContextFree.Run(() => RunAsync(watched, start, clock, framesAtStart));
        }
    }

    private async Task RunAsync(WatchedStream watched, Start start, TimeProvider clock, long framesSeen)
    {
        var limit = start.Limit;
        var quietSince = start.SentAt;
        var stalled = false;
        while (true)
        {
            await Task.Delay(CheckInterval, clock).ConfigureAwait(false);

            // The session is asked after the frames: a stop that lands in between makes the silence count for nothing.
            var frames = host.InboundFrameCount;
            var lookedAt = clock.GetTimestamp();
            var isRunning = host.IsRunning(watched.Session);
            lock (_gate)
            {
                var restart = watched.Restart;
                watched.Restart = null;
                if (!isRunning)
                {
                    if (restart is not null)
                    {
                        // The start is not recorded yet, or a stop has followed it. The next look tells.
                        continue;
                    }

                    if (ReferenceEquals(_watched, watched))
                    {
                        _watched = null;
                    }

                    return;
                }

                if (restart is not null)
                {
                    // At a higher rate the frames of the slower one were not due yet, so the board gets
                    // its time again. Otherwise the silence goes on: a caller that sends the start each
                    // second must hear of it too. One that has been reported goes on until a frame.
                    if (!stalled && restart.Limit < limit)
                    {
                        quietSince = restart.SentAt;
                    }

                    limit = restart.Limit;
                }
            }

            var silentTime = clock.GetElapsedTime(quietSince, lookedAt);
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

    /// <summary>A start that went out: the silence to report at its rate, and when it went out.</summary>
    private sealed record Start(TimeSpan Limit, long SentAt);

    /// <summary>The stream a loop watches.</summary>
    private sealed class WatchedStream(StreamingSession session)
    {
        public StreamingSession Session => session;

        /// <summary>A start that went out again and that the loop has not seen. Under <see cref="_gate"/>.</summary>
        public Start? Restart { get; set; }
    }
}
