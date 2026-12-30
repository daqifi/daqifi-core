using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Producers;
using Microsoft.Extensions.Logging;
using static Daqifi.Core.Internal.DiagnosticGuard;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// The commands and questions that make a connected board ready, in their order, for
/// <see cref="DaqifiDevice.InitializeAsync"/>.
/// </summary>
/// <remarks>
/// The device keeps what decides whose initialization this is: the ticket, the flow that marks what
/// this sends (issue #1246), and the state changes. It sets the flow before it calls
/// <see cref="RunAsync"/>. That must stay there: an <see cref="AsyncLocal{T}"/> set in here would be
/// gone once this returns.
/// </remarks>
internal sealed class DeviceInitializer(
    IDeviceInitializerHost host, DeviceIdentityReader identityReader, InitializationWaits waits)
{
    /// <summary>
    /// Delay in milliseconds between the stream-state commands of the <see cref="DaqifiDevice.InitializeAsync"/>
    /// SCPI setup sequence, giving the firmware time to act on each one before the next arrives.
    /// </summary>
    private const int InitScpiSettleDelayMs = 100;

    /// <summary>
    /// Inactivity window in milliseconds the <see cref="DaqifiDevice.InitializeAsync"/> SCPI setup exchange
    /// allows after a line arrives, before it treats the device as having finished.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Stated explicitly rather than defaulted because this is the knob the whole saving in
    /// issue #667 item 2 comes out of. The exchange ends one inactivity window after the last
    /// line, so once the terminator query has been answered this is pure waiting: the shorter
    /// it is, the sooner initialization finishes.
    /// </para>
    /// <para>
    /// The other two users of the same <c>SYSTem:ERRor?</c> terminator — the SD directory
    /// listing and the confirming-administration exchange — both raise their window to 1000ms,
    /// and this deliberately does not follow them. What they are protecting against is a
    /// verdict that trails an echo by more than the window: there, losing it means reporting an
    /// incomplete listing or failing a command the device actually accepted. Here it means
    /// only that the queue is not consulted, which is exactly where initialization stood before
    /// the terminator was added at all — the volunteered <c>**ERROR:</c> form is still read from
    /// the same response either way. The downside is therefore a lost improvement rather than a
    /// new failure, which buys a shorter window than they can take.
    /// </para>
    /// <para>
    /// 500ms rather than the 250ms default for headroom: on a device that echoes, the echo of
    /// the terminator command itself resets this clock immediately before the reply lands, and
    /// the bench Nyquist answers about 6ms after the write — so the realistic gap is tens of
    /// milliseconds and this leaves an order of magnitude over it, on a link slower than the
    /// USB CDC the figure was measured on. Bench-measured cost of the extra headroom over
    /// 250ms is about 250ms of the saving; see the PR for the A/B.
    /// </para>
    /// </remarks>
    private static readonly TimeSpan InitScpiCompletionTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>Runs the sequence once.</summary>
    /// <param name="expectedSerialNumber">The serial number the board must report first, if any.</param>
    /// <param name="preserveActiveStream">
    /// Whether to leave a running stream, and everything that it depends on, as it is.
    /// </param>
    /// <param name="channelPopulationTimeout">
    /// How long the board has to report its channels, and before that to say which unit it is.
    /// </param>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    internal async Task RunAsync(
        ulong? expectedSerialNumber,
        bool preserveActiveStream,
        TimeSpan channelPopulationTimeout,
        CancellationToken cancellationToken)
    {
        // A discovered address may have changed hands since the last reply (#1196).
        // Even stopping an orphaned stream must wait for this check on this connection.
        if (expectedSerialNumber is { } serial)
        {
            // Both values are firmware uint64s in decimal. Never reinterpret an all-digit
            // serial as hexadecimal, or fall back to matching a different discriminator.
            var expected = serial.ToString(CultureInfo.InvariantCulture);
            var reported = await identityReader.ReadAsync(
                DeviceIdentity.Create(expected), channelPopulationTimeout, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            host.ThrowIfInitializationOvertaken();

            if (reported.SerialNumber != expected)
            {
                throw new DeviceIdentityMismatchException(host.Name, expected, reported);
            }
        }

        // Stop a stream the board may still be running from an earlier session, and wait for
        // its frames to end, before anything below reads a reply (issue #1096). Without a
        // handler, so those frames are dropped rather than taken for this session's data.
        // An observing session leaves the stream alone (#385).
        if (!preserveActiveStream)
        {
            host.DropInboundMessages();
            await waits.WaitForStreamToStopAsync(cancellationToken).ConfigureAwait(false);
        }

        // Set up protocol handler for status messages
        host.HandleInboundMessages();

        // The reader has routed inbound messages here since CompleteConnect, so creating
        // the handler is all it takes for frames to reach it from this point on.

        // Empty the device's error queue before the setup block runs.
        //
        // The device keeps SCPI errors in a queue that survives a disconnect, and the
        // block below ends with one SYSTem:ERRor? whose answer it treats as the verdict on
        // the commands it just sent. One query pops one entry, so a device carrying old
        // entries answered that query with somebody else's error and failed the connect —
        // two stale entries were enough, and a dead stream (#899) leaves one behind on its
        // own (#898). Popping them all first is what makes the verdict mean what it says.
        //
        // An observing session skips the drain for the same reason it skips the terminator:
        // the entries belong to the session actually driving the device.
        if (!preserveActiveStream)
        {
            await host.OnInitializationStreamStoppedAsync(cancellationToken).ConfigureAwait(false);

            // Each exchange here asks one question, so its reply is all there is to wait for.
            using (host.EndExchangesOn(FinalReply.ErrorQueueEntry))
            {
                await host.DrainErrorQueueAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        // Send the text-mode SCPI setup commands via ExecuteTextCommandAsync so that
        // any -200 execution error response is captured rather than silently discarded
        // by the protobuf framing. The reader frames text for the duration of this call
        // and protobuf again afterward, ready to receive the SYSInfoPB? response.
        IReadOnlyList<string> initLines;

        // Scoped to this one exchange, not to InitializeAsync as a whole: the
        // capability-document read and everything after it stay on their completion windows
        // (issue #667 item 4).
        using (host.EndExchangesOn(FinalReply.ErrorQueueEntry))
        {
            // The async setup overload, so the settle delays between commands are awaited
            // rather than blocking the thread-pool thread in Thread.Sleep for 300ms
            // (issue #667, #485 success criterion 3). Awaiting also makes them
            // cancellable, so a cancelled InitializeAsync no longer has to wait out a
            // sleep already in progress before it can observe the token.
            initLines = await host.ExecuteTextCommandAsync(async token =>
            {
                // The token is observed immediately before every write, not just by the
                // delays. An awaited Task.Delay only sees cancellation while it is still
                // pending, so cancellation landing in the window between a delay
                // completing and the next Send would otherwise still put a state-changing
                // command on the wire after the caller had asked to stop.
                token.ThrowIfCancellationRequested();

                // Echo is a per-device text-mode setting, not stream state: this session
                // needs it off to parse its own replies, and the value is the same one any
                // other Core session already set. Safe to send either way.
                host.Send(ScpiMessageProducer.DisableDeviceEcho);

                // Everything below writes global stream state. A secondary "observe"
                // session must not touch it — the power-state and stream-format commands
                // reconfigure the same single acquisition another session is running, and
                // the derived hook re-routes where that acquisition is sent. (StopStreamData,
                // which would end it outright (#385), went out before the error-queue drain,
                // and only for a session that takes control: see InitializationWaits.)
                //
                // The terminator below is skipped with them, deliberately. Reading the
                // error queue pops the entry it returns, so an observe session that asked
                // for it could consume an error belonging to the session actually driving
                // the device. That path keeps the old behaviour and still waits out the
                // full response timeout; it is the rarer one, and not paying 600ms there
                // is not worth taking an entry that is not ours.
                if (preserveActiveStream)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(InitScpiSettleDelayMs), host.TimeProvider, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                host.Send(ScpiMessageProducer.TurnDeviceOn);
                await Task.Delay(TimeSpan.FromMilliseconds(InitScpiSettleDelayMs), host.TimeProvider, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                host.Send(ScpiMessageProducer.SetProtobufStreamFormat);
                await Task.Delay(TimeSpan.FromMilliseconds(InitScpiSettleDelayMs), host.TimeProvider, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                // Whatever else a derived class needs set before the device is asked to
                // describe itself. The streaming device routes the stream to USB here, and
                // that has to happen before the status request rather than after it: the
                // firmware keeps the stream interface a previous WiFi session left behind,
                // so a USB connect that asks for status first never receives the reply
                // (#897).
                host.OnSendingInitializationCommands();

                // None of the commands above answers unless something goes wrong, so
                // the exchange had nothing to complete on and sat out its whole 1000ms
                // response timeout on every connect (issue #667 item 2). Asking the error
                // queue gives it a reply to finish on: the wait loop flips to its 250ms
                // completion window as soon as this lands, which is the same terminator
                // trick the SD directory listing already uses for the same reason (#396).
                //
                // The settle delay before it is not optional. It is what makes the reply
                // mean something: the firmware has to have acted on the last command sent
                // and queued any complaint about it before we ask, or a command that failed
                // would be reported as "0, No error" and the check below would never see it.
                await Task.Delay(TimeSpan.FromMilliseconds(InitScpiSettleDelayMs), host.TimeProvider, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                host.Send(ScpiMessageProducer.GetSystemError);
            },
            responseTimeout: TimeSpan.FromSeconds(1),
            completionTimeout: InitScpiCompletionTimeout,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        host.ThrowIfInitializationOvertaken();

        // The device's verdict on the setup commands comes from its error queue: the reply
        // to the SYSTem:ERRor? terminator above, read by its shape wherever it sits. The
        // **ERROR line the firmware volunteers today is only a fallback for when no reply
        // arrived, because the firmware is dropping it (#991, #1146,
        // daqifi-nyquist-firmware#1274). ErrorQueueVerdict is the same reading every other
        // confirming operation uses.
        //
        // The queue was emptied before the block started, so the reply can only be about
        // the commands the block itself sent. Surface a refusal so callers know the device
        // is not in the expected state, via a typed exception so it can be classified
        // without matching on the message. No verdict at all is not treated as a refusal:
        // a slow device produces that, as before.
        //
        // The observe path sent no terminator and did not drain, so any queue-shaped reply
        // in its lines is not about its own commands and must not overrule a refusal it
        // volunteered: there, the volunteered line alone decides, as it always has.
        var verdict = ErrorQueueVerdict.Read(initLines);
        var refusalLine = preserveActiveStream
            ? initLines.FirstOrDefault(ScpiResponseClassifier.IsScpiErrorLine)
            : verdict.ErrorLine;
        if (refusalLine != null && !preserveActiveStream && verdict.ErrorCode == DaqifiDevice.UndefinedHeaderErrorCode
            && await host.LacksOptionalInitializationCommandAsync(cancellationToken).ConfigureAwait(false))
        {
            host.ThrowIfInitializationOvertaken();
            refusalLine = null;
        }

        if (refusalLine != null)
        {
            var trimmedErrorLine = refusalLine.Trim();
            var message = $"Device returned a SCPI error during initialization: {trimmedErrorLine}";

            // Firmware 3.10.0 refuses SYSTem:ECHO and SYSInfoPB? alike while a session is live
            // (issue #1233). Nothing it does answer then says which channels the board has, so
            // there is no point in going on: the wait for the channels would only time out.
            if (preserveActiveStream && trimmedErrorLine.Contains("-221", StringComparison.Ordinal))
            {
                message += ". The device is streaming or recording, and its firmware does not describe the "
                    + "device to another connection until that ends, so it cannot be observed.";
            }

            throw new ScpiInitializationErrorException(
                message,
                initLines,
                trimmedErrorLine);
        }

        // Query device info and block until the device reports its channel
        // configuration. This replaces the previous fixed delay, which returned an
        // unpopulated device on serial/CDC connections whose first status message
        // had not yet arrived.
        await waits.WaitForChannelsPopulatedAsync(
            channelPopulationTimeout,
            cancellationToken).ConfigureAwait(false);

        // The next connection's status ends that wait too.
        host.ThrowIfInitializationOvertaken();

        // Ask the device to describe itself, now that it has reported its board and
        // firmware version — Supports(CapabilityDocument) fails closed on an unknown
        // firmware version, so an earlier read would skip on every device. This is its own
        // SCPI round-trip rather than something folded into status processing: the
        // document does not ride along in the protobuf status message, and a text exchange
        // stops decoding protobuf frames, which is only safe at a quiescent point like this
        // one. It runs before OnDeviceInitializingAsync so derived-class initialization
        // already sees the device's own capabilities.
        await TryReadCapabilityDocumentAsync(cancellationToken).ConfigureAwait(false);
        host.ThrowIfInitializationOvertaken();

        if (!preserveActiveStream)
        {
            await host.OnDeviceDescribedAsync(cancellationToken).ConfigureAwait(false);
            host.ThrowIfInitializationOvertaken();
        }

        // Run any derived-class initialization (e.g. routing the stream to USB) as part of
        // this try/catch so a failure there leaves the device in a consistent terminal state
        // rather than a falsely-ready device. Ready is only reached after it succeeds,
        // so a failed init can be safely retried.
        await host.OnDeviceInitializingAsync(preserveActiveStream, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the capability-document read during initialization, absorbing any failure.
    /// </summary>
    /// <remarks>
    /// The document is an enrichment, never a requirement: a device that cannot supply one is
    /// fully usable on its board-derived capabilities, so letting a failed read fail the whole
    /// initialization would newly refuse devices that work today. Cancellation still
    /// propagates — that is the caller's own request, not a device fault.
    /// </remarks>
    private async Task TryReadCapabilityDocumentAsync(CancellationToken cancellationToken)
    {
        try
        {
            await host.ReadCapabilityDocumentAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            SafeLog(() => host.Logger.LogDebug(
                ex,
                "[InitializeAsync] Reading the capability document failed; keeping board-derived capabilities."));
        }
    }
}
