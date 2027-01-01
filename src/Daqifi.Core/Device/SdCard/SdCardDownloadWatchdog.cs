using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Runs the transfers of SD card files, one at a time, and gives up on one that hangs, so that
/// neither a deadline nor a cancellation waits for a read that never returns.
/// </summary>
/// <remarks>
/// One instance lives as long as the device. It knows nothing of the transfer itself, which is
/// <see cref="SdCardDownload"/>.
/// </remarks>
internal sealed class SdCardDownloadWatchdog(ISdCardOperationHost host)
{
    /// <summary>
    /// Admits one SD download at a time. A download that hits its deadline is ABANDONED, not
    /// stopped — its worker can still be parked in native I/O holding the transport stream —
    /// so the gate is released only when that worker actually finishes, however long that
    /// takes. Without it, a caller retrying against a device that stays wedged (an "import
    /// all" loop, say) would start a second reader on the same stream, which is the framing
    /// corruption <see cref="DaqifiDevice"/> already refuses to risk when restarting its
    /// reader, and would stack another permanently blocked thread each time (#399).
    /// </summary>
    /// <remarks>
    /// Deliberately not disposed: we only ever wait on it and release it, never <see cref="SemaphoreSlim.AvailableWaitHandle"/>,
    /// so there is no handle to release — and an abandoned worker may release this long after
    /// the device is disposed, which would otherwise fault a continuation nobody observes.
    /// </remarks>
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// Set while a download that its caller cancelled holds <see cref="_gate"/> and has
    /// not unwound, which it normally does within one read.
    /// </summary>
    private volatile bool _cancelledDownloadUnwinding;

    /// <summary>
    /// Set while the download that holds <see cref="_gate"/> reads the rest of a file it
    /// gave up. That is known to end, so the next download waits for it.
    /// </summary>
    private volatile bool _discardingRestOfFile;

    /// <summary>How long the next download gives a cancelled one to notice that it was cancelled.</summary>
    private static readonly TimeSpan CancelledGrace = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long the caller of a download that failed on this side, such as on a full disk, waits
    /// while the rest of the file is read. After it, the failure is reported and the reading goes on.
    /// </summary>
    private static readonly TimeSpan FailedGrace = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a download waits for its worker after the device's connection ends, before it
    /// gives the worker up (#1102). Twice the receiver's end-of-file confirmation window, so a
    /// transfer that already has the marker finishes that confirmation, which a closing link
    /// answers at once, and keeps the file.
    /// </summary>
    private static readonly TimeSpan ConnectionEndedGrace = SdCardFileReceiver.EndOfFileConfirmationWindow * 2;

    /// <summary>
    /// Completed by <see cref="OnConnectionEnded"/> when the device's connection ends, for the
    /// download that holds <see cref="_gate"/> right now; <c>null</c> when none does
    /// (#1102).
    /// </summary>
    /// <remarks>
    /// Published and cleared only by <see cref="RunAsync"/>, inside its hold on
    /// the gate, so there is at most one. Written and read with full fences on both sides: the
    /// download publishes it and then reads the connection state, the device writes the state and
    /// then reads this, so at least one of them sees the other and a drop in between is never
    /// missed. Its continuations run asynchronously, because it is completed on whatever thread
    /// reported the drop, inside the device's state change.
    /// </remarks>
    private TaskCompletionSource? _connectionEnded;

    private TimeProvider Clock => host.TimeProvider;

    /// <summary>Whether no transfer runs, not even one that was given up on.</summary>
    internal bool IsIdle => _gate.CurrentCount > 0;

    /// <summary>
    /// Tells the transfer that runs now, if any, that the device's connection has ended. The caller
    /// counts the connection first, so a transfer that publishes its signal after this read finds
    /// the new count instead.
    /// </summary>
    internal void OnConnectionEnded() =>
        Interlocked.CompareExchange(ref _connectionEnded, null, null)?.TrySetResult();

    /// <summary>
    /// Tells that the transfer that runs now only reads the rest of a file it gave up, so the next
    /// download waits for it.
    /// </summary>
    internal void OnDiscardingRestOfFile() => _discardingRestOfFile = true;

    /// <summary>
    /// Takes <see cref="_gate"/>, waiting only for a cancelled download that is unwinding.
    /// </summary>
    /// <returns><c>false</c> when the gate is held by a download that is not known to end.</returns>
    private async Task<bool> TryEnterAsync(TimeSpan budget, CancellationToken cancellationToken)
    {
        if (_gate.Wait(0))
        {
            return true;
        }

        if (_cancelledDownloadUnwinding
            && await _gate.WaitAsync(CancelledGrace, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        return _discardingRestOfFile
            && await _gate.WaitAsync(budget, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// How long after its last bytes a download is given up on regardless of what it is doing. It is
    /// just past the cooperative <paramref name="budget"/> so that a transfer which IS observing
    /// its token still fails through the receiver's own timeout — which reports how many
    /// bytes arrived — and the hard deadline only decides the case where it is not.
    /// </summary>
    private static TimeSpan HardDeadlineFor(TimeSpan budget)
    {
        var graceMs = Math.Clamp(budget.TotalMilliseconds * 0.1, 100, 5000);
        return budget + TimeSpan.FromMilliseconds(graceMs);
    }

    /// <summary>
    /// Runs an SD download on a worker task and races it against a hard deadline, so neither
    /// the deadline nor the caller's cancellation depends on the transfer being somewhere it
    /// can observe a token (#399). On expiry the worker is abandoned rather than awaited. The
    /// device's connection ending is a third contender, and abandons the worker the same way
    /// (#1102).
    /// </summary>
    /// <param name="operation">
    /// The transfer. Receives a token cancelled by caller cancellation or the deadline, whichever
    /// comes first, and a second one cancelled only when the worker is abandoned. The second is
    /// for the operation lock: while it is cancelled, a teardown does not wait for this worker
    /// (#1097).
    /// </param>
    /// <param name="budget">The cooperative budget; the hard deadline is <see cref="HardDeadlineFor"/> of it.</param>
    /// <param name="fileName">Used only in the <see cref="SdCardTransferStalledException"/>.</param>
    /// <param name="received">
    /// How much of the file has arrived so far, for the same exception, and when: the deadline counts
    /// from the last bytes, so a large file that still arrives is not cut off.
    /// </param>
    /// <param name="isStillConnected">
    /// Whether the connection that the download started on is still up. One that was replaced counts
    /// as a connection that ended.
    /// </param>
    /// <param name="cancellationToken">The caller's token, observed by the race itself and not only by the worker.</param>
    /// <param name="onWorkerAbandoned">
    /// Invoked, before this method throws, when the worker is given up on while still running.
    /// Lets the caller skip any cleanup that would touch the transport the abandoned worker
    /// still owns.
    /// </param>
    /// <param name="failedBeforeTheEnd">
    /// Completes with the transfer's own failure when the worker goes on to read the rest of the
    /// file. The caller gets that failure after <see cref="FailedGrace"/> at the latest.
    /// </param>
    /// <exception cref="SdCardBusyException">
    /// Thrown when a previous download still owns <see cref="_gate"/> — it is either
    /// genuinely in flight or was abandoned and is still parked on the transport.
    /// </exception>
    internal async Task RunAsync(
        Func<CancellationToken, CancellationToken, Task> operation,
        TimeSpan budget,
        string fileName,
        SdCardReceivedBytes received,
        Func<bool> isStillConnected,
        CancellationToken cancellationToken,
        Action onWorkerAbandoned,
        Task<Exception> failedBeforeTheEnd)
    {
        // Checked before taking the gate so a cancelled caller neither acquires it nor gets an
        // answer about some other transfer.
        cancellationToken.ThrowIfCancellationRequested();

        // Fail fast rather than becoming a second reader on a stream an abandoned transfer
        // still holds, unless that transfer is on its way out.
        if (!await TryEnterAsync(budget, cancellationToken).ConfigureAwait(false))
        {
            // Cancellation wins when it raced the gate check — the same precedence the abandon
            // path below applies. The caller asked to stop; that is a truer answer than a
            // report about a different download.
            cancellationToken.ThrowIfCancellationRequested();

            throw new SdCardBusyException(
                "A previous SD card download is still in flight, or was abandoned after timing out and " +
                "is still parked on the transport. Reconnect the device before retrying.");
        }

        // Released exactly once, by whichever path is last to be done with the worker: the
        // finally below in the normal case, or the abandon-path continuation when the worker
        // finally unwinds. Interlocked because a worker that completes right at the deadline
        // boundary can reach both.
        var gateReleased = 0;
        void ReleaseGate()
        {
            if (Interlocked.Exchange(ref gateReleased, 1) != 0)
            {
                return;
            }

            _cancelledDownloadUnwinding = false;
            _discardingRestOfFile = false;

            try
            {
                _gate.Release();
            }
            catch (ObjectDisposedException)
            {
                // The device was disposed while a transfer was still abandoned. Benign
                // teardown, and this can run from a discarded continuation — never throw.
            }
        }

        // Published while this download holds the gate, so a drop from here on reaches it (#1102).
        // The fence of the exchange comes before the reads below; a drop that the device reported
        // before the publish is caught by them instead, a reconnect since by the generation.
        var connectionEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _connectionEnded, connectionEnded);
        if (!isStillConnected())
        {
            connectionEnded.TrySetResult();
        }

        var hardDeadline = HardDeadlineFor(budget);

        // Cancelled on the abandon path below, so it still reaches the worker if the worker only
        // returns long after the race was decided. linkedCts is what the worker observes: caller
        // cancellation OR the deadline.
        var hardDeadlineCts = new CancellationTokenSource();
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, hardDeadlineCts.Token);

        // Stops the racing delay the moment the outcome is decided — without it, a download
        // that finishes in a second would leave a 30-minute timer registered behind it.
        var raceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Cancelled only on the abandon path below, never by the deadline timer or the caller
        // alone: a worker that is still unwinding on its own keeps the teardown courtesy wait.
        var abandonedCts = new CancellationTokenSource();

        received.StartWaiting();

        // LongRunning (a dedicated thread, not a pooled one): the transfer's synchronous
        // prefix — the consumer stop-and-join, PrepareSdInterface's blocking writes — otherwise
        // runs on the CALLING thread up to the first await, which on a UI thread means a
        // wedged device freezes the window, and which would put that prefix outside the very
        // deadline it needs to be inside. A pooled Task.Run would also tie up a worker for the
        // transfer's full blocking duration. Pass CancellationToken.None to StartNew itself:
        // the worker's own token still cancels its waits, and "cancelled before start" must
        // not surface as an operation fault. (Mirrors WifiBridgeActivator, #294/#295/#326.)
        var workerTask = Task.Factory.StartNew(
            () => operation(linkedCts.Token, abandonedCts.Token),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();

        // Completes when no bytes have arrived for the whole deadline. Rounded up to the timer's
        // millisecond, so that less than one is still waited for and not polled.
        async Task WaitForHardDeadlineAsync()
        {
            TimeSpan left;
            while ((left = hardDeadline - received.QuietFor) > TimeSpan.Zero)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(left.TotalMilliseconds)), Clock, raceCts.Token)
                    .ConfigureAwait(false);
            }
        }

        try
        {
            // The worker first: when it has already finished, its own outcome wins even if the
            // connection ended at the same moment.
            var deadlineTask = WaitForHardDeadlineAsync();
            var winner = await Task.WhenAny(workerTask, deadlineTask, connectionEnded.Task, failedBeforeTheEnd)
                .ConfigureAwait(false);

            if (winner == failedBeforeTheEnd && !workerTask.IsCompleted)
            {
                winner = await Task.WhenAny(
                    workerTask,
                    deadlineTask,
                    Task.Delay(FailedGrace, Clock, raceCts.Token)).ConfigureAwait(false);
            }

            // A connection that ended gives the worker a short grace before it is given up on. A
            // transfer that already has the end-of-file marker is only confirming nothing follows
            // it, and the closing link is what answers that: given the moment, it completes with
            // the whole file instead of losing it to the drop. A read parked on the dead link
            // never returns, and the grace bounds the wait for it.
            if (winner == connectionEnded.Task && !workerTask.IsCompleted)
            {
                winner = await Task.WhenAny(
                    workerTask,
                    deadlineTask,
                    Task.Delay(ConnectionEndedGrace, Clock, raceCts.Token)).ConfigureAwait(false);
            }

            // Only abandon when the worker is genuinely still running: WhenAny can hand back
            // the delay even though the worker completed at that same boundary, and awaiting
            // it below honors that result instead of discarding it.
            if (winner != workerTask && !workerTask.IsCompleted)
            {
                // Tell the caller before unwinding: the worker keeps running and keeps the
                // transport, so any cleanup that would write to it has to be skipped.
                onWorkerAbandoned();

                // Before the caller hears of the cancellation, so that its next download sees it.
                _cancelledDownloadUnwinding = cancellationToken.IsCancellationRequested
                    && !connectionEnded.Task.IsCompleted;

                // And tell a disconnect not to wait for the operation lock this worker holds:
                // the transport close that ends its parked read comes after that wait (#1097).
                abandonedCts.Cancel();

                // Without this a late-returning worker could run one more state-changing step
                // after the caller already threw. It is also what stops the worker when the
                // connection ended.
                hardDeadlineCts.Cancel();

                // The worker may be parked in native serial I/O that no token can interrupt, so
                // it is ABANDONED, not awaited — waiting for it is the hang being bounded here.
                // Observe its eventual fault so it cannot resurface as an UnobservedTaskException,
                // and dispose the sources only once it is done with them (disposing early would
                // turn its pending waits into ObjectDisposedException instead of cancellation).
                _ = workerTask.ContinueWith(
                    t =>
                    {
                        _ = t.Exception;
                        linkedCts.Dispose();
                        hardDeadlineCts.Dispose();
                        abandonedCts.Dispose();

                        // Only now is the transport genuinely free for another download.
                        ReleaseGate();
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);

                // Prefer surfacing caller cancellation over a generic timeout when both raced.
                cancellationToken.ThrowIfCancellationRequested();

                if (failedBeforeTheEnd.IsCompletedSuccessfully)
                {
                    ExceptionDispatchInfo.Throw(await failedBeforeTheEnd.ConfigureAwait(false));
                }

                // A connection that ended is the truer answer than the deadline: nothing more of
                // the file could arrive, and the caller needs to reconnect either way.
                throw connectionEnded.Task.IsCompleted
                    ? SdCardTransferStalledException.ForLostConnection(fileName, received.Bytes)
                    : SdCardTransferStalledException.ForAbandonedTransfer(fileName, received.Bytes, hardDeadline);
            }

            // Propagate success or the transfer's own exception unchanged.
            await workerTask.ConfigureAwait(false);
        }
        finally
        {
            // Before the gate can be released below, so a later download never finds this one's
            // signal. A drop reported after this is not this download's to see.
            Interlocked.CompareExchange(ref _connectionEnded, null, connectionEnded);

            raceCts.Cancel();
            raceCts.Dispose();

            // The abandon path hands disposal and the gate to its continuation instead; do it
            // here only when the worker actually finished (the common, non-hung case).
            if (workerTask.IsCompleted)
            {
                linkedCts.Dispose();
                hardDeadlineCts.Dispose();
                abandonedCts.Dispose();
                ReleaseGate();
            }
        }
    }
}
