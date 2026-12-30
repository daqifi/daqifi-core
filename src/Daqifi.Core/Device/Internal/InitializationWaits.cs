using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using static Daqifi.Core.Internal.DiagnosticGuard;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// The two waits of <see cref="DaqifiDevice.InitializeAsync"/>: for the frames of a stream that
/// still runs to end, and for the device to report its channels. Extracted from
/// <see cref="DaqifiDevice"/> (issue #480), which keeps the order of the sequence and the decision
/// which initialization owns the connection.
/// </summary>
internal sealed class InitializationWaits
{
    /// <summary>
    /// Set while <see cref="WaitForChannelsPopulatedAsync"/> is in flight, so that wait sees each
    /// status message and the channels it populated without subscribing to a public event, where
    /// its outcome would depend on the application's handlers (issue #1247).
    /// </summary>
    /// <remarks>
    /// Only one such wait runs at a time on a connection -- a second concurrent
    /// <see cref="DaqifiDevice.InitializeAsync"/> on the same instance waits for the first and takes its
    /// result, see <c>DaqifiDevice.TryBeginInitialization</c> -- so a single field is enough. A wait
    /// left over from a connection that has since been replaced clears the field only if it
    /// still holds its own callbacks.
    /// </remarks>
    private ChannelPopulationWait? _channelPopulationWait;

    /// <summary>
    /// The callbacks of one <see cref="WaitForChannelsPopulatedAsync"/>. One object, so they are
    /// installed and removed together.
    /// </summary>
    /// <param name="OnStatus">
    /// Receives a status message before it is applied, on the consumer thread that applies it.
    /// </param>
    /// <param name="OnPopulated">
    /// Receives the analog and digital channel counts of that status, later in the same call.
    /// </param>
    internal sealed record ChannelPopulationWait(
        Action<DaqifiOutMessage> OnStatus,
        Action<int, int> OnPopulated);

    /// <summary>
    /// Interval at which <see cref="DaqifiDevice.InitializeAsync"/> re-sends <c>GetDeviceInfo</c> while
    /// waiting for the first status message. Serial/CDC devices can miss the initial
    /// request while the port is still settling, so the request is repeated until
    /// channels populate or the timeout elapses.
    /// </summary>
    internal static readonly TimeSpan ChannelPopulationPollInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long to wait for an answer to <c>GetDeviceInfo</c>, and whether to ask again after it.
    /// </summary>
    /// <remarks>
    /// Rounded up to whole milliseconds, because <see cref="Task.Delay(TimeSpan)"/> drops the rest.
    /// With less than a millisecond left the wait took no time at all, and the loop sent hundreds of
    /// requests before its time was up. A streaming board queues an error for each, and the next
    /// connect failed on one of them. Nor is there a request once the time is up: nobody would
    /// read the reply.
    /// </remarks>
    /// <param name="remaining">The time that is left, more than zero.</param>
    internal static (TimeSpan Pause, bool AsksAgain) NextPoll(TimeSpan remaining) =>
        remaining > ChannelPopulationPollInterval
            ? (ChannelPopulationPollInterval, true)
            : (TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)), false);

    /// <summary>
    /// How long the input has to stay free of protobuf frames after <see cref="DaqifiDevice.InitializeAsync"/>
    /// stops the stream before it reads the error queue (issue #1096).
    /// </summary>
    /// <remarks>
    /// A board that kept streaming after its last session ended sends frames until the stop takes
    /// effect and the frames already in flight have arrived. A text exchange that opens before then
    /// sees the frames as one long reply: they keep restarting its inactivity window, so it runs
    /// to its 5 s ceiling, and the error-queue reply it asked for is lost among them. On the bench
    /// Nq1 that was 5.1 s of a 6.6 s connect, every time. At 100 Hz a frame arrives every 10 ms,
    /// so 100 ms without one means the stream has stopped. On an idle board this is the whole
    /// cost, and it replaces the settle delay the stop had inside the setup block, so an idle
    /// connect takes no longer than before.
    /// </remarks>
    private static readonly TimeSpan StreamStopQuietWindow = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Upper bound on the wait for <see cref="StreamStopQuietWindow"/>. A device that keeps
    /// sending frames after the stop costs the connect this much and no more, and the connect
    /// then carries on as it did before issue #1096.
    /// </summary>
    private static readonly TimeSpan StreamStopQuietMaximumWait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How often <see cref="WaitForStreamToStopAsync"/> looks again, once
    /// <see cref="StreamStopQuietWindow"/> has passed, for the reader to come back from a read
    /// with nothing (issue #1141). The serial and TCP transports time a read out after 50 ms, so
    /// on an idle line that takes up to about 100 ms.
    /// </summary>
    private static readonly TimeSpan StreamStopReaderPollInterval = TimeSpan.FromMilliseconds(5);

    /// <summary>
    /// Timestamp on <see cref="IInitializationWaitHost.TimeProvider"/> of the last protobuf frame that arrived while no
    /// protocol handler was installed. <see cref="WaitForStreamToStopAsync"/> reads it to tell
    /// whether the board is still sending.
    /// </summary>
    /// <remarks>
    /// Written only while there is no handler, which is the window between a connect and its
    /// <see cref="DaqifiDevice.InitializeAsync"/>. A stream this session runs has a handler, so its frames
    /// never pay for the timestamp.
    /// </remarks>
    private long _lastUnhandledFrameTimestamp;

    private readonly IInitializationWaitHost _host;

    /// <summary>Creates the waits for one device.</summary>
    /// <param name="host">The device that is initialized.</param>
    internal InitializationWaits(IInitializationWaitHost host)
    {
        _host = host;
    }

    /// <summary>
    /// The wait for channels that is in flight, or <c>null</c>. The device tells it of each status
    /// message, before and after it applies the message.
    /// </summary>
    internal ChannelPopulationWait? PendingChannelWait => _channelPopulationWait;

    /// <summary>
    /// Notes that a frame arrived while the device had no protocol handler. Called on the reader's thread.
    /// </summary>
    internal void NoteUnhandledFrame() =>
        Volatile.Write(ref _lastUnhandledFrameTimestamp, _host.TimeProvider.GetTimestamp());

    /// <summary>
    /// Sends <c>StopStreamData</c> and waits until no protobuf frame has arrived for
    /// <see cref="StreamStopQuietWindow"/> and the reader has since found the line empty, or for
    /// <see cref="StreamStopQuietMaximumWait"/> at most.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A board keeps streaming when its session ends without a stop: the app crashed or was
    /// killed, or the USB host let go of a board that kept its power. The next connect used to
    /// read the error queue while the frames were still arriving, and that exchange ran to its
    /// 5 s ceiling (issue #1096). Stopping first and letting the frames end puts every exchange
    /// after it on a quiet line, as on an idle board.
    /// </para>
    /// <para>
    /// The stop goes out before the error-queue drain rather than inside the setup block, so it is
    /// outside the block's <c>SYSTem:ERRor?</c> verdict: a complaint about it is popped by the
    /// drain instead. That costs nothing that was ever seen. The stop is valid whether the board
    /// streams or not, and the verdict has answered "no error" for it on every connect so far.
    /// </para>
    /// <para>
    /// Must run while the device has no protocol handler: only frames that arrive with
    /// no handler are timed.
    /// </para>
    /// </remarks>
    internal async Task WaitForStreamToStopAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var clock = _host.TimeProvider;
        var reader = _host.RunningReader;
        var stopSentAt = clock.GetTimestamp();
        _host.Send(ScpiMessageProducer.StopStreaming);

        // Where the reader's count of reads stood when the window last ran out, and the frame it
        // ran out after. Null while the window is still running.
        long? readsWhenQuiet = null;
        var quietSince = 0L;

        while (true)
        {
            // Nothing is worth waiting for on a connection that has ended.
            _host.ThrowIfInitializationOvertaken();

            // Asked before the frame time is read: the reader hands a read's frames on before it
            // reads again, so an empty read seen here comes after every frame time it left.
            var readerSawQuiet = readsWhenQuiet is { } reads && reader!.HasFinishedEmptyReadStartedAfter(reads);

            // A frame from before the stop is not news: the window starts at the stop at the
            // earliest.
            var lastFrameAt = Math.Max(stopSentAt, Volatile.Read(ref _lastUnhandledFrameTimestamp));
            var quietFor = clock.GetElapsedTime(lastFrameAt);
            var windowRanOut = quietFor >= StreamStopQuietWindow;

            // No frame for the window is only quiet if the reader was looking. A reader the host
            // stalled for longer than the window — a GC pause, a descheduled thread, a laptop
            // waking up — hands on no frames either, while the board's last ones wait unread
            // (issue #1141). So once the window runs out, a read has to begin and come back
            // empty with no newer frame. A read that began after this point and found nothing
            // means every byte sent before it was read and handed on. A consumer that is not
            // the device's own reader cannot be asked, and is trusted on the window alone, as
            // before.
            if (windowRanOut && (reader is null || (readerSawQuiet && lastFrameAt == quietSince)))
            {
                if (lastFrameAt > stopSentAt)
                {
                    SafeLog(() => _host.Logger.LogDebug(
                        "[InitializeAsync] The device was still streaming; its frames stopped {ElapsedMs:F0}ms after the stop.",
                        clock.GetElapsedTime(stopSentAt, lastFrameAt).TotalMilliseconds));
                }

                return;
            }

            if (!windowRanOut)
            {
                readsWhenQuiet = null;
            }
            else if (readsWhenQuiet is null || lastFrameAt != quietSince)
            {
                readsWhenQuiet = reader!.ReadsStarted;
                quietSince = lastFrameAt;
            }

            if (clock.GetElapsedTime(stopSentAt) >= StreamStopQuietMaximumWait)
            {
                if (windowRanOut)
                {
                    SafeLog(() => _host.Logger.LogWarning(
                        "[InitializeAsync] No frame for {WindowMs:F0}ms, but the reader had not found the line empty {WaitMs:F0}ms after the stop; continuing.",
                        StreamStopQuietWindow.TotalMilliseconds,
                        StreamStopQuietMaximumWait.TotalMilliseconds));
                }
                else
                {
                    SafeLog(() => _host.Logger.LogWarning(
                        "[InitializeAsync] The device was still sending frames {WaitMs:F0}ms after the stop; continuing.",
                        StreamStopQuietMaximumWait.TotalMilliseconds));
                }

                return;
            }

            var delay = windowRanOut ? StreamStopReaderPollInterval : StreamStopQuietWindow - quietFor;
            await Task.Delay(delay, clock, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Sends <c>GetDeviceInfo</c> and waits for the device to report a channel configuration
    /// Core can use — channels, and an identity to read them by — re-sending the request
    /// periodically until one arrives or the timeout elapses.
    /// </summary>
    /// <param name="timeout">Maximum time to wait before failing.</param>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <returns>A task that completes once channels are populated.</returns>
    /// <exception cref="ChannelPopulationTimeoutException">
    /// Thrown when no channels are populated within <paramref name="timeout"/>, and when the
    /// only statuses that arrived could not identify the device. It derives from
    /// <see cref="TimeoutException"/> and carries what the device said when asked why.
    /// </exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    internal async Task WaitForChannelsPopulatedAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var populatedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // What was rejected, for the failure message. Locals rather than fields: they belong to
        // this one wait, and both of the callbacks below run on the consumer
        // thread, in that order, within the same call that delivers a status message. They are
        // read once more, at the deadline, from the waiting thread and without a barrier of
        // their own: a stale read there can only cost the more precise failure message, which
        // is why they are counters and not the decision itself.
        var identifiesDevice = false;
        var rejectedCount = 0;
        var rejectedAnalogCount = 0;
        var rejectedDigitalCount = 0;
        var rejectedMissing = string.Empty;

        void OnStatusMessage(DaqifiOutMessage message)
        {
            identifiesDevice = StatusIdentifiesDevice(message);
            if (!identifiesDevice)
            {
                rejectedMissing = DescribeMissingIdentity(message);
            }
        }

        void OnPopulated(int analogCount, int digitalCount)
        {
            // Only complete on a status that actually reported channels. A status with zero
            // channels would otherwise satisfy the wait with an empty device — the exact
            // outcome this method exists to prevent.
            if (analogCount + digitalCount == 0)
            {
                return;
            }

            // The same reasoning, one step further out: a channel count is not a device
            // description. A status that cannot say which device sent it leaves the connect
            // with nothing to work from — the part number is what picks the board's channel
            // resolution and rate ceiling, and Supports() fails closed on an absent firmware
            // version, which skips the capability-document read that would have corrected
            // them. Taking such a status reports a device that is wrong about itself and says
            // nothing about being wrong (issue #922). Discard the frame and keep waiting: the
            // loop below re-asks, and a device that identifies itself on a later status is
            // still a good connect.
            if (!identifiesDevice)
            {
                rejectedCount++;
                rejectedAnalogCount = analogCount;
                rejectedDigitalCount = digitalCount;
                SafeLog(() => _host.Logger.LogWarning(
                    "[InitializeAsync] Ignoring a status message with {AnalogCount} analog and {DigitalCount} digital channel(s) that does not identify the device ({Missing}).",
                    analogCount,
                    digitalCount,
                    rejectedMissing));
                return;
            }

            populatedTcs.TrySetResult(true);
        }

        // Installed before sending so a fast response cannot slip through the window between
        // Send() and the wait.
        var wait = new ChannelPopulationWait(OnStatusMessage, OnPopulated);
        _host.WriteWhileInitializing(() => _channelPopulationWait = wait);
        try
        {
            // On the device's clock (issue #637). This wait is bounded by the caller's
            // timeout, which is counted in seconds, so a fake clock is what lets a test reach
            // the give-up branch without spending them.
            var clock = _host.TimeProvider;
            var startedAt = clock.GetTimestamp();

            // Query device info – expects a protobuf response, so use plain Send()
            // now that the setup exchange has put the reader back on protobuf.
            _host.Send(ScpiMessageProducer.GetDeviceInfo);

            // If the response arrived synchronously (e.g. the consumer thread populated the
            // channels before we reached the wait loop), short-circuit. We gate on the
            // completion source rather than Channels.Count so we only react to a status
            // received after this init began — a prior session may have left stale
            // channels behind (Disconnect does not clear them), and a fresh SYSInfoPB?
            // response always repopulates them regardless.
            if (populatedTcs.Task.IsCompleted)
            {
                return;
            }

            while (true)
            {
                var remaining = timeout - clock.GetElapsedTime(startedAt);
                if (remaining <= TimeSpan.Zero)
                {
                    _host.ThrowIfInitializationOvertaken();

                    // Out of time. A device that answered with a status Core could not use is a
                    // different failure from one that answered nothing, and the caller can only
                    // act on it if it is told which happened — so say so here rather than fall
                    // through to the generic message below.
                    if (rejectedCount > 0 && !populatedTcs.Task.IsCompleted)
                    {
                        throw await DiagnoseChannelPopulation().UnidentifiedStatusAsync(
                            timeout,
                            rejectedAnalogCount,
                            rejectedDigitalCount,
                            rejectedMissing,
                            cancellationToken).ConfigureAwait(false);
                    }

                    break;
                }

                var (pollDelay, asksAgain) = NextPoll(remaining);

                var completed = await Task.WhenAny(
                    populatedTcs.Task,
                    Task.Delay(pollDelay, clock, cancellationToken)).ConfigureAwait(false);

                if (completed == populatedTcs.Task)
                {
                    return;
                }

                // The delay elapsed (or was canceled). Honor a result that arrived in the same
                // window as cancellation rather than discarding it, then surface cancellation
                // before re-requesting.
                if (populatedTcs.Task.IsCompleted)
                {
                    return;
                }

                cancellationToken.ThrowIfCancellationRequested();
                _host.ThrowIfInitializationOvertaken();

                // Re-request device info: serial/CDC devices can miss the first request
                // while the port is still settling. Not when this resumed only after the deadline.
                if (asksAgain && clock.GetElapsedTime(startedAt) < timeout)
                {
                    _host.Send(ScpiMessageProducer.GetDeviceInfo);
                }
            }

            // The channels may have been populated right at the timeout boundary.
            if (populatedTcs.Task.IsCompleted)
            {
                return;
            }

            throw await DiagnoseChannelPopulation().NoStatusAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Only our own: a wait that outlived its connection must not take away the callbacks
            // of the initialization running on the next one (issue #943).
            Interlocked.CompareExchange(ref _channelPopulationWait, null, wait);
        }
    }

    /// <summary>
    /// Asks why the channel-population wait came up empty, for the exception it is about to throw.
    /// </summary>
    private ChannelPopulationDiagnosis DiagnoseChannelPopulation() => new(
        _host.Name,
        _host.Logger,
        _host.AskAsync,
        _host.ThrowIfInitializationOvertaken);

    /// <summary>
    /// Returns <c>true</c> when a status message says which device sent it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A part number and a firmware version are the two fields the rest of a connect is built
    /// on. The part number selects the board, and with it the channel resolution, the digital
    /// channel count and the sample-rate ceiling. The firmware version decides every
    /// <see cref="DaqifiDevice.Supports"/> check, including the capability-document read that would replace
    /// those assumed values with the device's own.
    /// </para>
    /// <para>
    /// The serial number is deliberately not required. It only names the unit, nothing reads it
    /// to decide behaviour, and demanding it would fail a connect over a field that costs the
    /// caller a column heading.
    /// </para>
    /// </remarks>
    /// <param name="message">The status message to judge.</param>
    private static bool StatusIdentifiesDevice(DaqifiOutMessage message)
        => !string.IsNullOrWhiteSpace(message.DevicePn)
           && !string.IsNullOrWhiteSpace(message.DeviceFwRev);

    /// <summary>
    /// Names the identity fields a status message did not carry, for the failure message.
    /// </summary>
    /// <param name="message">The status message that was rejected.</param>
    private static string DescribeMissingIdentity(DaqifiOutMessage message)
    {
        var noPartNumber = string.IsNullOrWhiteSpace(message.DevicePn);
        var noFirmwareVersion = string.IsNullOrWhiteSpace(message.DeviceFwRev);

        if (noPartNumber && noFirmwareVersion)
        {
            return "no part number and no firmware version";
        }

        return noPartNumber ? "no part number" : "no firmware version";
    }
}
