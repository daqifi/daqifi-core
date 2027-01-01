using Daqifi.Core.Communication.Consumers;
using Daqifi.Core.Communication.Transport;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using static Daqifi.Core.Internal.DiagnosticGuard;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// Runs a text (SCPI) exchange on the device's stream: takes the operation lock, switches the
/// device's reader from framing protobuf to framing reply lines, collects those lines, and
/// switches it back — extracted from <see cref="DaqifiDevice"/> so the device delegates rather
/// than hosts it (issue #344).
/// </summary>
/// <remarks>
/// <para>
/// This is the primitive nearly every non-streaming device operation is built on: the SD card
/// operations, the diagnostics, the LAN chip info and the confirming administration commands all
/// reach it through <see cref="IDeviceOperationHost.ExecuteTextCommandAsync"/>. It is also the
/// most order-sensitive code in the device — the prepare/finalize pairing, the outbound drain and
/// the stale-line boundaries each close a specific reported defect, and the comments below say
/// which. Read them before moving anything. The lines themselves, and the boundaries that say which of
/// them can be an answer, are in <see cref="ExchangeLines"/>.
/// </para>
/// <para>
/// An exchange used to stop the protobuf reader, start a separate line reader for the reply, and
/// then stop that one and restart the first — about 135 ms of every exchange, and a restart that a
/// stuck stream could refuse, leaving the device with no reader on the wire (issues #383, #900).
/// The device now
/// keeps one reader for its whole connection and the exchange only changes how that reader frames
/// what it reads (<see cref="ITextExchangeHost.BeginTextCaptureAsync"/>). A raw capture still stops the
/// reader, because it reads the stream itself.
/// </para>
/// <para>
/// The engine holds no state of its own beyond its host. Everything it coordinates —
/// the operation lock, the re-entrancy flag, the reader, the transport — belongs to the device
/// and is reached through <see cref="ITextExchangeHost"/>, whose remarks explain why three of
/// those members must stay synchronous.
/// </para>
/// </remarks>
internal sealed class TextExchangeEngine
{
    /// <summary>
    /// How long the exchange listens in text mode before it takes the stale-line boundary, so that
    /// a late reply to an earlier command which lands just as the exchange opens is counted as
    /// stale rather than as this exchange's answer.
    /// </summary>
    /// <remarks>
    /// Was an unnamed <c>50</c> that also covered starting a separate text reader; named because it
    /// is one of the waits driven by <see cref="ITextExchangeHost.TimeProvider"/> (issue #637).
    /// Kept at 50 ms when the separate reader went away (issue #900): the reader no longer needs to
    /// start, but the window it gives the stale-line boundary is what the boundary's guarantees were
    /// measured against, and shortening it is a change to that boundary, not to the reader.
    /// </remarks>
    private static readonly TimeSpan TextModeSettleDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Read timeout a raw capture holds the stream at, in milliseconds.
    /// </summary>
    /// <remarks>
    /// The one production caller of <see cref="ExecuteRawCaptureAsync"/> is the SD file download,
    /// and it reads the stream itself rather than through a consumer. Over USB serial a read that
    /// times out returns zero bytes rather than throwing, and the receiver reads zero bytes as
    /// "the device went quiet" and fails the transfer — so the stream's read timeout <i>is</i> that
    /// transfer's stall tolerance, and a short one would abort a download over an ordinary gap in
    /// the device's reply. That tolerance used to be the serial transport's post-open 500 ms,
    /// implicitly; #900 shortened that value to keep consumer stops immediate. The capture asks
    /// for the same 500 ms here instead, where the reason it needs a long read is written down,
    /// so the two can move independently.
    /// </remarks>
    private const int RawCaptureReadTimeoutMs = 500;

    private readonly ITextExchangeHost _host;

    internal TextExchangeEngine(ITextExchangeHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    /// <summary>
    /// Takes exclusive use of the device and hands the transport stream to the caller for raw
    /// byte access, with the device's reader stopped for the duration. Everything is restored
    /// when the action completes, however it completes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Runs under the device's operation lock, on the same protocol
    /// <see cref="ExecuteAsync"/> uses — including nested re-entry for a flow that already holds
    /// it. Until #493 this was the one path that took the stream without excluding anything: a
    /// status poll from another thread would acquire the exchange lock uncontended and put a
    /// second reader on the same stream mid-capture, and a plain <see cref="DaqifiDevice.Send{T}"/>
    /// was not even deferred, so its reply landed inside the captured bytes. The capture window
    /// is therefore also what makes other flows' sends defer; they are replayed on the way out.
    /// </para>
    /// <para>
    /// Captures can be long — an SD download of a large file can take hours — so a competing text
    /// exchange now waits that long rather than corrupting the transfer. Callers who cannot
    /// wait should pass a cancellation token: it is observed while queueing for the lock.
    /// </para>
    /// <para>
    /// This is the one path that still stops and restarts the device's reader. A text exchange
    /// only changes how the reader frames what it reads (issue #900), but a raw capture reads the
    /// stream itself, so the reader has to be off it.
    /// </para>
    /// </remarks>
    /// <param name="rawAction">
    /// An async function that receives the transport stream and performs raw I/O.
    /// The device's reader will not read from the stream while this action is executing.
    /// </param>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected, disconnecting or disposed.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the device has no transport-based connection.</exception>
    /// <exception cref="TransportNotConnectedException">Thrown when the transport dropped while this capture waited for the lock.</exception>
    /// <exception cref="OperationCanceledException">Thrown when cancelled, including while waiting for the lock.</exception>
    internal async Task ExecuteRawCaptureAsync(
        Func<Stream, CancellationToken, Task> rawAction,
        CancellationToken cancellationToken = default)
    {
        _host.EnsureConnected(cancellationToken);

        // A capture takes the device's reader off the stream, so it obeys the same nesting rule
        // an exchange does: one at a time per flow. The lock does not cover this — a nested call
        // runs nested by design — and without the guard an inner capture's finally would restart
        // the reader while the outer capture still owns the stream, putting a second reader on it.
        // A capture opened inside a text exchange would stop the reader that exchange is
        // collecting its reply from.
        if (_host.IsInsideTextExchange)
        {
            throw new InvalidOperationException(
                "ExecuteRawCaptureAsync is not re-entrant: this flow is already inside "
                + "another raw capture or a text exchange, and both depend on the device's "
                + "message reader and its stream.");
        }

        // A flow that already owns the lock — an exclusive block, or the SD operations' own
        // prepare/restore exchanges (#407) — runs nested rather than waiting on a semaphore it
        // is itself holding, and leaves the release to the owner. Same rule as ExecuteAsync.
        var ownsLock = !_host.HoldsOperationLock;
        if (ownsLock)
        {
            await WaitForLockAsync("ExecuteRawCaptureAsync", cancellationToken).ConfigureAwait(false);

            // Claimed in this frame, not behind an await: an AsyncLocal write flows forward to
            // this frame's callees but never back to its caller, and the callees — the raw
            // action and every Send() it makes — are exactly who must see it. See the remarks
            // on ITextExchangeHost. This is also what starts deferring other flows' sends.
            _host.EnterOperationLockOwnership();
        }

        // Claims the stream for this flow, so anything the raw action calls that would take the
        // reader again is caught by the guard above (or by ExecuteAsync's) rather than
        // restarting or reframing the reader underneath this capture.
        _host.IsInsideTextExchange = true;

        try
        {
            // All validation runs INSIDE the lock. Everything checked before the wait was
            // checked against a session that may have been torn down while this flow queued
            // behind another operation — the same TOCTOU window #186 closed for the text
            // exchange, and a wider one here because captures are long.
            var transport = RequireTransport("ExecuteRawCaptureAsync");

            // Let anything queued before this capture opened reach the wire while the protobuf
            // consumer is still the one reading (issue #342). Deferral only parks sends that
            // arrive from here on; a command queued microseconds earlier would otherwise be
            // written mid-capture and its reply read as captured content.
            //
            // Deliberately OUTSIDE the try/finally below: this is the one step that can throw (a
            // cancelled token) before the reader has been stopped, and a throw from here then
            // leaves the reader exactly as it found it, with nothing to restart.
            await _host.DrainOutboundQueueAsync(cancellationToken).ConfigureAwait(false);

            var capturedStream = transport.Stream;
            int? originalCaptureReadTimeout = null;
            try
            {
                // Stop the device's reader so it doesn't compete for stream bytes
                StopReaderForRawCapture();

                // Lengthen the read only now the reader is down. Doing it first would hand the
                // reader a long read and the stop above would have to wait that read out, which
                // is the cost #916 removed.
                originalCaptureReadTimeout =
                    TryLengthenReadTimeout(capturedStream, RawCaptureReadTimeoutMs);

                // Hand the stream to the caller for raw I/O
                await rawAction(capturedStream, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // Restored before the reader restarts, so the restarted reader is the one that
                // sees the short operational timeout and stays promptly stoppable.
                RestoreReadTimeout(capturedStream, originalCaptureReadTimeout);

                RestartReaderAfterRawCapture();
            }
        }
        finally
        {
            _host.IsInsideTextExchange = false;

            // Only the flow that took the lock releases it; a nested capture leaves that to the
            // block that owns it. The release replays the sends parked while the capture ran,
            // before the semaphore is handed on, so they are queued ahead of whatever runs next.
            if (ownsLock)
            {
                _host.ExitOperationLockOwnership();
            }
        }
    }

    /// <summary>
    /// Waits for the device's operation lock. The caller claims it in its own frame afterwards; see the
    /// remarks on <see cref="ITextExchangeHost"/>.
    /// </summary>
    private async Task WaitForLockAsync(string operation, CancellationToken cancellationToken)
    {
        try
        {
            await _host.WaitForOperationLockAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException ex)
        {
            // Dispose() raced ahead of us and disposed the semaphore. Surface the same clean failure as
            // RequireTransport, instead of leaking a low-level teardown exception to callers. The original
            // is kept as InnerException so this rare race stays diagnosable.
            throw new DeviceNotConnectedException(
                $"{operation} cannot run because the device is disposed.", ex, isShuttingDown: true);
        }
    }

    /// <summary>The device's transport, or an exception that says why nothing can be sent on it.</summary>
    private IStreamTransport RequireTransport(string operation)
    {
        if (_host.IsShuttingDown)
        {
            throw new DeviceNotConnectedException(
                $"{operation} cannot run while the device is disposing or disconnecting.", isShuttingDown: true);
        }

        _host.EnsureConnected();

        var transport = _host.Transport
            ?? throw new InvalidOperationException($"{operation} requires a transport-based connection.");

        // The device-level IsConnected check above is status-based and can still report Connected when the
        // underlying transport has dropped (e.g. a serial port closed by an unplug or a DTR-triggered MCU
        // reset mid-connect). Detect that here and fail typed, rather than dereferencing Stream and surfacing
        // the framework's raw "BaseStream is only available when the port is open." message (issue #238).
        return transport.IsConnected
            ? transport
            : throw new TransportNotConnectedException("Device transport is no longer connected.");
    }

    /// <summary>
    /// The longest timeout an exchange accepts. The waits behind it take at most about 49 days, and
    /// the overall ceiling is five response timeouts, so an unbounded value would fail part-way
    /// through an exchange whose commands had already been sent.
    /// </summary>
    internal static readonly TimeSpan MaxTimeout = TimeSpan.FromMilliseconds(int.MaxValue);

    private static void ThrowIfTimeoutOutOfRange(TimeSpan timeout, string paramName)
    {
        if (timeout <= TimeSpan.Zero || timeout > MaxTimeout)
        {
            throw new ArgumentOutOfRangeException(
                paramName, timeout, "Timeout must be positive and no more than int.MaxValue milliseconds.");
        }
    }

    /// <summary>
    /// Executes a text-based command by switching the device's reader to framing reply lines,
    /// collecting the lines the device sends, then switching it back to protobuf.
    /// </summary>
    /// <remarks>
    /// The parameter contract — including what the prepare and finalize phases guarantee — is
    /// documented on <see cref="DaqifiDevice.ExecuteTextCommandAsync(Action, TimeSpan?, TimeSpan?, Func{CancellationToken, Task}, Func{Task}, bool, CancellationToken)"/>,
    /// the seam callers actually use.
    /// </remarks>
    internal async Task<IReadOnlyList<string>> ExecuteAsync(
        Func<CancellationToken, Task>? prepareAsync,
        Func<Task>? finalizeAsync,
        Func<CancellationToken, Task> setupActionAsync,
        TimeSpan responseTimeout,
        TimeSpan completionTimeout,
        bool keepBlankLines,
        CancellationToken cancellationToken)
    {
        ThrowIfTimeoutOutOfRange(responseTimeout, nameof(responseTimeout));
        ThrowIfTimeoutOutOfRange(completionTimeout, nameof(completionTimeout));

        cancellationToken.ThrowIfCancellationRequested();

        // Async-context re-entrancy detection: a setupAction that calls
        // ExecuteTextCommandAsync on the same device would install its own
        // capture on the reader and then switch the reader back to protobuf
        // underneath the outer exchange. Surface as a clean exception rather
        // than wedging on the operation lock forever.
        // AsyncLocal flows across await thread hops so this catches
        // re-entry even when the inner call resumes on a different
        // thread than the outer call.
        // The flag covers a raw capture's swap too, so this also catches an
        // exchange opened from inside one — same corruption, same answer.
        if (_host.IsInsideTextExchange)
        {
            throw new InvalidOperationException(
                "ExecuteTextCommandAsync is not re-entrant on the same device; "
                + "do not call it from inside a setupAction callback or a raw capture.");
        }

        // The exchange runs under the device's operation lock. A flow that already owns it —
        // one inside RunExclusiveAsync, typically — runs nested rather than waiting on a
        // semaphore it is itself holding, and leaves the release to the owner.
        var ownsLock = !_host.HoldsOperationLock;
        if (ownsLock)
        {
            await WaitForLockAsync("ExecuteTextCommandAsync", cancellationToken).ConfigureAwait(false);

            // Claimed in this frame, not behind an await: an AsyncLocal write flows forward to
            // this frame's callees but never back to its caller, and the callees are exactly who
            // must see it. See the remarks on ITextExchangeHost.
            _host.EnterOperationLockOwnership();
        }

        // Whether the exchange got past validation and so owes its finalize phase, and whether
        // it is on its way out normally rather than with an exception unwinding. Both are read
        // only by the finalize block in the outer finally below.
        var exchangeStarted = false;
        var completedNormally = false;
        try
        {
            // All validation runs INSIDE the lock so a competing thread
            // calling DisconnectAsync() / Dispose() while we're blocked
            // on the acquisition above doesn't leave us with a stale
            // transport / consumer reference (closes the TOCTOU window
            // documented in #186).
            RequireTransport("ExecuteTextCommandAsync");

            // An exchange before this one can have given up on an answer that is still on its way: over WiFi,
            // a board sometimes takes more than a second. Nothing in the answer says which question it
            // belongs to, so it has to be in before this exchange asks its own. Inside the lock, because the
            // exchange that gave up can be the one this flow waited for.
            var isAnswerOurs = await _host.WaitForLateAnswersAsync(cancellationToken).ConfigureAwait(false);

            // Only now: the wait above is an exchange too. Set in this frame, for the reason given at
            // EnterOperationLockOwnership.
            _host.IsInsideTextExchange = true;

            // Past validation: from here on the exchange acts on the device, so its finalize
            // phase (if any) is owed however this ends — including a prepare phase that failed
            // part-way and left the device half-way into the state it was establishing.
            exchangeStarted = true;

            // Elapsed time for this exchange, read through the device's clock rather than a
            // Stopwatch (issue #637). On the real device TimeProvider.System.GetTimestamp() IS
            // Stopwatch.GetTimestamp(), so this is the same monotonic tick source it always
            // was — still deliberately not a wall clock, because a clock that steps (NTP, a
            // correction) would move these deadlines under a request already in flight. What
            // it buys is a test that can drive the first-response timeout below without
            // waiting it out.
            var clock = _host.TimeProvider;
            var startedAt = clock.GetTimestamp();
            long ElapsedMs() => (long)clock.GetElapsedTime(startedAt).TotalMilliseconds;

            // Prepare phase, if any. Deliberately here: inside the lock, so no competing text
            // exchange can interleave between it and the setup action below and undo the state
            // it establishes; and before the reader is switched to text, so the wait it typically
            // needs cannot widen the stale-line boundary taken further down. Any device output it
            // provokes is still framed as protobuf at this point, exactly as before the exchange.
            if (prepareAsync != null)
            {
                await prepareAsync(cancellationToken).ConfigureAwait(false);

                Log(logger => logger.LogDebug("[ExecuteTextCommandAsync] Prepare phase completed at {ElapsedMs}ms", ElapsedMs()));
            }

            // Let anything queued before this exchange opened reach the wire while the reader still
            // frames protobuf, so its reply is not mistaken for an answer to a command this
            // exchange is about to send (issue #342). New sends from other threads are already
            // parked by this point, so the queue can only shrink.
            //
            // Deliberately before the text capture below begins: this is the one step here that
            // can throw (a cancelled token), and a throw from here then leaves the reader exactly
            // as it found it, with nothing to put back.
            await _host.DrainOutboundQueueAsync(cancellationToken).ConfigureAwait(false);

            var lines = new ExchangeLines(_host);

            // Switch the device's reader to framing lines for this exchange. Nothing is stopped
            // or started: the reader that has been running since connect keeps running, keeps
            // reporting its read failures to the device (issue #378), and keeps its transport's
            // health sink — it only frames what it reads differently until the capture ends. That
            // is what took the consumer swap's cost out of every exchange, and the restart a stuck
            // stream could refuse, leaving no reader on the wire (issues #383, #900).
            var questionsBefore = _host.QuestionsSent;
            var isAnswered = false;
            var capture = await _host.BeginTextCaptureAsync(lines.Add, lines.AddProgress, cancellationToken).ConfigureAwait(false);
            try
            {
                Log(logger => logger.LogDebug("[ExecuteTextCommandAsync] Reader framing text at {ElapsedMs}ms", ElapsedMs()));

                // ConfigureAwait(false): the lock is held, so resuming on a captured
                // sync context (e.g. UI thread) would deadlock if that thread calls Disconnect().
                await Task.Delay(TextModeSettleDelay, clock, cancellationToken).ConfigureAwait(false);

                var staleLineCount = lines.MarkOpening();
                if (staleLineCount > 0)
                {
                    Log(logger => logger.LogDebug(
                        "[ExecuteTextCommandAsync] Discarding {StaleLineCount} line(s) received before this exchange sent anything",
                        staleLineCount));
                }

                // Test-only seam (issue #553): a no-op on the real device, so this changes
                // nothing here. It exists so a test double can release a line into the transport
                // in the capture-to-send window below — normally sub-millisecond, and otherwise
                // unreachable by any delay-based or access-counted test double.
                _host.OnStaleLineBoundaryCaptured();

                // Execute the setup action (sends SCPI commands). ConfigureAwait(false)
                // matches the surrounding lock-protected awaits.
                await setupActionAsync(cancellationToken).ConfigureAwait(false);

                lines.MarkSent();

                // Test-only seam (issue #632), the counterpart of the one above: a no-op on the
                // real device, so this changes nothing here. It exists so a test double can
                // release a line into the transport at a point the pre-send rules provably do
                // not cover, instead of guessing at that point with a wall-clock delay racing
                // this exchange's own response timeout.
                _host.OnSendBoundaryCaptured();

                Log(logger => logger.LogDebug("[ExecuteTextCommandAsync] Setup action completed at {ElapsedMs}ms", ElapsedMs()));

                isAnswered = await WaitForReplyAsync(
                    lines, responseTimeout, completionTimeout, ElapsedMs, cancellationToken).ConfigureAwait(false);

                // Test-only seam (issue #634), the third of these and a no-op on the real
                // device. It publishes which phase the wait above just ended in: a test that
                // cares whether the exchange recognised the reply can then ask, instead of
                // inferring it from how long the whole call took on a machine whose scheduler
                // it does not control.
                _host.OnReplyWaitCompleted(isAnswered);

                var collectedLineCount = lines.Arrived.Lines;
                Log(logger => logger.LogDebug("[ExecuteTextCommandAsync] Collection complete at {ElapsedMs}ms, {LineCount} lines", ElapsedMs(), collectedLineCount));
            }
            finally
            {
                // Back to protobuf, on every exit path — a cancellation and a throwing setup
                // action included. Never throws, so it cannot mask the failure unwinding.
                capture.Dispose();

                // Also after a cancellation: the question is out, and the device answers it all the same.
                if (!isAnswered && _host.QuestionsSent != questionsBefore)
                {
                    _host.RecordUnanswered();
                }

                Log(logger => logger.LogDebug("[ExecuteTextCommandAsync] Total elapsed: {ElapsedMs}ms", ElapsedMs()));
            }

            // While an older answer can still come in, a line that did can be that one. The commands had to go
            // out all the same, because one of them can stop a stream or restore a setting. So this counts as
            // no answer, which every caller has to handle anyway, and the next exchange waits again.
            if (!isAnswerOurs)
            {
                Log(logger => logger.LogWarning(
                    "[ExecuteTextCommandAsync] The answer to an earlier question can still come in, so what came in "
                    + "now counts as no answer"));
            }

            IReadOnlyList<string> result = isAnswerOurs ? lines.Answer(keepBlankLines) : [];
            completedNormally = true;
            return result;
        }
        finally
        {
            // Finalize phase, if any — the mirror of the prepare phase above, and deliberately
            // still inside the lock: an exchange that switches shared device state on the way in
            // has to switch it back before anything else can run, or the pairing is only half
            // serialized (#407). It runs after the reader is back on protobuf, just as the prepare
            // phase ran before the reader was switched to text.
            // A failure here is never thrown from this point: doing so would abandon the rest of
            // the finally, leaking the lock this exchange holds. It is held until after the
            // release below and dealt with there.
            Exception? finalizeFailure = null;
            if (exchangeStarted && finalizeAsync != null)
            {
                try
                {
                    await finalizeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    finalizeFailure = ex;
                }
            }

            _host.IsInsideTextExchange = false;

            // Only the flow that took the lock releases it; a nested exchange leaves it to the
            // RunExclusiveAsync block that owns it. Parked sends are flushed before the release
            // so they are queued ahead of whatever runs next, and the release absorbs a Dispose
            // that already tore the semaphore down (Dispose acquires the lock first, but
            // proceeds anyway if that acquisition times out).
            if (ownsLock)
            {
                _host.ExitOperationLockOwnership();
            }

            if (finalizeFailure != null)
            {
                if (completedNormally)
                {
                    // Nothing else is unwinding, so a failed restore is the only failure there
                    // is. Surface it rather than report a success the device never got back
                    // from — the caller's next command would run against the wrong state.
                    // Rethrown only now, with the lock already released, so a failed restore
                    // cannot also wedge the device.
                    ExceptionDispatchInfo.Capture(finalizeFailure).Throw();
                }

                // Otherwise an exception is already on its way to the caller, and it is the one
                // that explains what went wrong. Replacing it with this one would lose the
                // diagnosis, so the cleanup failure is logged instead: cleanup never hides the
                // failure that caused the cleanup.
                Log(logger => logger.LogError(
                    finalizeFailure,
                    "The text exchange's finalize phase failed while another failure was already "
                    + "unwinding. The original failure is being surfaced to the caller; the device "
                    + "may be left in the state the prepare phase established."));
            }
        }
    }

    /// <summary>
    /// Waits until the device has finished answering, or has not answered in time. The wait has two phases,
    /// each ended by inactivity: up to <paramref name="responseTimeout"/> for the first answer, then
    /// <paramref name="completionTimeout"/> after the last bytes. "Inactivity" means no bytes at all: a
    /// complete line and more of an unfinished one both restart the window (the second since issue #977).
    /// A reply that the exchange was told to end on ends the wait at once.
    /// </summary>
    /// <remarks>
    /// Timed off the clock's monotonic timestamp rather than DateTime.UtcNow: these are elapsed-time
    /// deadlines, and a wall clock that steps (NTP, a DST-less clock correction) would move them under a
    /// request already in flight.
    /// </remarks>
    /// <returns>Whether the device answered, and so which phase the wait ended in.</returns>
    private async Task<bool> WaitForReplyAsync(
        ExchangeLines lines, TimeSpan responseTimeout, TimeSpan completionTimeout, Func<long> elapsedMs,
        CancellationToken cancellationToken)
    {
        var clock = _host.TimeProvider;
        var startedAt = clock.GetTimestamp();
        var lastActivityAt = startedAt;

        // The overall ceiling: collection never runs longer than this however busy the device is, so a
        // device that talks forever cannot hold the operation lock forever.
        var maxWait = responseTimeout * 5;

        // What has arrived so far is looked at before the loop, not only as news inside it. A real device can
        // answer in single-digit milliseconds, before the exchange gets here. A reply that the loop never saw
        // arrive would leave it in the long first phase (an ~8x stall on some diagnostics reads, issue #592),
        // and a terminator would never end it. The count is taken first, so a line that lands during the two
        // questions below is news for the loop.
        var seen = lines.Arrived;
        var answered = lines.HasAnswer();
        if (answered)
        {
            Log(logger => logger.LogDebug("[ExecuteTextCommandAsync] First response already present entering wait loop"));
        }

        if (lines.HasTerminator(0, seen.Lines))
        {
            Log(logger => logger.LogDebug("[ExecuteTextCommandAsync] Terminator reply already present entering wait loop"));
            return answered;
        }

        while (true)
        {
            var quietLimit = answered ? completionTimeout : responseTimeout;
            var untilQuiet = quietLimit - clock.GetElapsedTime(lastActivityAt);
            var untilCeiling = maxWait - clock.GetElapsedTime(startedAt);
            var waitFor = untilQuiet < untilCeiling ? untilQuiet : untilCeiling;
            if (waitFor <= TimeSpan.Zero)
            {
                return answered;
            }

            try
            {
                // ConfigureAwait(false) for the same reason as every other await here: this exchange
                // holds the device's operation lock across it, so resuming on a captured sync context
                // would deadlock if that thread calls Disconnect().
                await lines.WaitForMoreThan(seen).WaitAsync(waitFor, clock, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The window expired with nothing new. Not an error — it is how both phases end. Fall
                // through: the loop reads the clock and the lines again, so a line that landed in the same
                // instant is still counted.
            }

            var now = lines.Arrived;
            if (now == seen)
            {
                continue;
            }

            // More of a line that has not ended is activity, not an answer (issue #977): the quiet window
            // starts again, but the wait stays in its first phase. maxWait still bounds a device that never
            // ends its line.
            var firstNewLine = seen.Lines;
            seen = now;
            lastActivityAt = clock.GetTimestamp();
            if (now.Lines == firstNewLine)
            {
                continue;
            }

            // Asked of the lines, not of their count: a new line can be a leftover blank that the result will
            // not hold. Otherwise the wait stops early on a line that then vanishes, and the exchange reports
            // silence for a device that was still answering.
            if (!answered && lines.HasAnswer())
            {
                answered = true;
                Log(logger => logger.LogDebug("[ExecuteTextCommandAsync] First response at {ElapsedMs}ms", elapsedMs()));
            }

            // Only the lines that just arrived are examined: an earlier one that was going to end this
            // exchange already did, and re-reading the whole response on every arrival would make a long SD
            // listing quadratic in the number of lines it collects.
            if (lines.HasTerminator(firstNewLine, now.Lines))
            {
                Log(logger => logger.LogDebug("[ExecuteTextCommandAsync] Terminator reply at {ElapsedMs}ms; ending collection", elapsedMs()));
                return answered;
            }
        }
    }

    /// <summary>
    /// Lengthens the stream's read timeout for the duration of a raw capture, and returns the
    /// value it replaced so <see cref="RestoreReadTimeout"/> can put it back.
    /// </summary>
    /// <remarks>
    /// One-way: a stream whose timeout is already at least <paramref name="timeoutMs"/> is left
    /// alone, so a capture can never shorten a read the transport chose to make long.
    /// </remarks>
    /// <param name="stream">The transport stream.</param>
    /// <param name="timeoutMs">The read timeout the capture needs, in milliseconds.</param>
    /// <returns>
    /// The timeout that was replaced, or <c>null</c> when nothing was changed — because the stream
    /// cannot time out, because it was already long enough, or because it refused the assignment.
    /// </returns>
    private static int? TryLengthenReadTimeout(Stream stream, int timeoutMs)
    {
        if (!stream.CanTimeout)
        {
            return null;
        }

        try
        {
            var current = stream.ReadTimeout;

            // Timeout.Infinite is longer than any finite value, not shorter than all of them,
            // which a plain numeric comparison against -1 gets backwards.
            var currentIsLongEnough = current == Timeout.Infinite || current >= timeoutMs;
            if (currentIsLongEnough)
            {
                return null;
            }

            stream.ReadTimeout = timeoutMs;
            return current;
        }
        catch
        {
            // Some streams expose CanTimeout and still refuse the assignment; leave it alone.
            return null;
        }
    }

    /// <summary>
    /// Puts back a read timeout that <see cref="TryLengthenReadTimeout"/> replaced. A <c>null</c>
    /// original means nothing was changed, so nothing is restored.
    /// </summary>
    /// <remarks>
    /// Never throws: it runs from a <c>finally</c>, where an exception would mask the failure
    /// already unwinding.
    /// </remarks>
    private static void RestoreReadTimeout(Stream stream, int? originalReadTimeout)
    {
        if (originalReadTimeout is not { } original)
        {
            return;
        }

        try
        {
            if (stream.CanTimeout)
            {
                stream.ReadTimeout = original;
            }
        }
        catch
        {
            // Ignore failures when restoring timeout.
        }
    }

    /// <summary>
    /// Detaches the device's inbound handler and stops the device's reader so it does not compete
    /// with a raw capture for stream bytes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Detached first because the stop is bounded: a reader parked in a read that outlasts it is
    /// still alive during the capture, and when that read finally returns captured bytes it frames
    /// them as protobuf. An SD log <i>is</i> protobuf frames, so without the detach the device would
    /// be handed old status and stream frames as if they were live.
    /// <see cref="RestartReaderAfterRawCapture"/> re-attaches however the restart goes, because the
    /// same subscription carries every text exchange's reply lines too.
    /// </para>
    /// <para>
    /// The consumer is snapshotted once. The field behind it is mutable — a teardown nulls it —
    /// and the capture's lock does not exclude teardown, which proceeds anyway once its bounded
    /// courtesy wait expires. This mirrors what <see cref="RestartReaderAfterRawCapture"/> does
    /// for the same reason.
    /// </para>
    /// </remarks>
    private void StopReaderForRawCapture()
    {
        var consumer = _host.MessageConsumer;
        if (consumer == null)
        {
            return;
        }

        _host.DetachInboundHandler(consumer);
        var stopped = consumer.StopSafely(timeoutMs: 1000);
        if (!stopped)
        {
            consumer.Stop();
        }
    }

    /// <summary>
    /// Restarts the device's reader after a raw capture has stopped it.
    /// </summary>
    /// <remarks>
    /// The stop joins the reader thread with a bounded timeout, so a reader parked in a slow
    /// blocking <see cref="Stream.Read(byte[], int, int)"/> can still be alive here.
    /// <see cref="StreamMessageConsumer{T}.Start"/> absorbs that case by waiting a grace period
    /// for the stopped reader to exit (issue #383).
    /// <para>
    /// If it still refuses, the reader's read is not returning at all — the stream is stuck.
    /// Deliberately do <b>not</b> recover by binding a fresh consumer to that same stream: a new
    /// instance would be a second concurrent reader on it, which is exactly the framing
    /// corruption the guard exists to prevent, and it would block on the stuck stream anyway.
    /// The consumer is left stopped. The next text exchange asks it to start again before it
    /// relies on it (<see cref="ITextExchangeHost.BeginTextCaptureAsync"/>), and so does a stream
    /// start (<see cref="DaqifiDevice.EnsureMessageReaderRunning"/>); each fails with the same
    /// refusal if the stream is still stuck, so the problem is surfaced rather than read as
    /// silence. The refusal is also raised on the device's <c>ErrorOccurred</c> surface at once
    /// (issue #975), because the log line alone does not reach a caller that gives Core no logger.
    /// </para>
    /// <para>
    /// The inbound handler is re-attached whether or not the start succeeds. Left detached after a
    /// refused start, a reader that the next exchange does manage to revive would read for nobody:
    /// no frames, and no reply lines either. Attaching is idempotent.
    /// </para>
    /// <para>
    /// Never throws: it runs from a <c>finally</c> block, where an exception would mask the real
    /// failure already unwinding. The consumer is snapshotted once up front for the reason given
    /// on <see cref="StopReaderForRawCapture"/>.
    /// </para>
    /// </remarks>
    private void RestartReaderAfterRawCapture()
    {
        var consumer = _host.MessageConsumer;
        if (consumer == null)
        {
            return;
        }

        try
        {
            consumer.Start();
        }
        catch (ConsumerThreadNotExitedException ex)
        {
            Log(logger => logger.LogError(
                ex,
                "The previous message consumer thread did not exit, so the consumer was left stopped. "
                + "The device stream appears stuck; a reconnect is required to resume inbound messages."));

            // The log line is not enough: a caller that gives Core no logger never sees it, and
            // the device still reports Connected (issue #975).
            _host.ReportReaderRestartFailure(new ConsumerThreadNotExitedException(
                "After a raw capture, the device's message reader could not start again because its "
                + "previous thread has not exited. The device stream appears stuck. No stream frame "
                + "or reply is read until the reader starts again; reconnect the device.",
                ex));
        }
        catch (Exception ex)
        {
            // e.g. ObjectDisposedException from a concurrent Dispose(). Swallow rather than let
            // it escape a finally block and replace the operation's real exception.
            Log(logger => logger.LogError(ex, "Failed to restart the message consumer after a raw capture."));
        }
        finally
        {
            try
            {
                _host.AttachInboundHandler(consumer);
            }
            catch (Exception ex)
            {
                Log(logger => logger.LogError(ex, "Failed to re-attach the inbound handler after a raw capture."));
            }
        }
    }

    private void Log(Action<ILogger> logAction) => SafeLog(() => logAction(_host.Logger));
}
