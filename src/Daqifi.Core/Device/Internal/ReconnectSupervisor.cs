using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Internal;
using static Daqifi.Core.Internal.DiagnosticGuard;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// Rebuilds a device session that was lost, on the policy the device was given (issue #379).
/// </summary>
/// <remarks>
/// <para>
/// Extracted verbatim from <see cref="DaqifiDevice"/> (issue #480). The device keeps the public
/// surface — <c>ReconnectOptions</c>, <c>IsReconnecting</c>, <c>CancelReconnect</c> and the three
/// events — and delegates the whole of the mechanism here: the single-flight guard, the session
/// epoch, the backoff ladder, the supersede/unwind protocol, and the give-up report.
/// </para>
/// <para>
/// <b>The session epoch is the load-bearing idea.</b> A caller's <c>Connect</c>, <c>Disconnect</c>
/// or <c>Dispose</c> bumps it; the loop captures it when it starts and re-checks it before every
/// step that touches device state, and once more under the device's lifecycle lock when that step
/// opens or closes the connection. That is what lets a teardown return immediately instead of
/// blocking on a loop that may be calling back into it, and it is why cancellation alone is not
/// enough — an attempt already inside a blocking transport connect runs to completion regardless,
/// so the loop has to be able to discover afterwards that the session it just built is not wanted.
/// </para>
/// </remarks>
internal sealed class ReconnectSupervisor
{
    private readonly IReconnectHost _host;

    private ReconnectOptions _options = new();

    // Makes "claim the loop, or record the drop it turns away" and "release the loop and take the
    // drop it turned away" each one step, so a drop can never be recorded after the loop that
    // would replay it has already looked. Held only for those few assignments.
    private readonly Lock _loopGate = new();

    // The running loop's cancellation source, or null while idle. One field rather than a
    // "running" flag beside a nullable source, so "running with nothing to cancel" cannot be
    // represented. Guards against a second loop being started by the Lost that a failing
    // attempt's own teardown can produce. Written under _loopGate; read without it by Cancel.
    private CancellationTokenSource? _runningLoop;

    // The epoch of a drop the single-flight guard turned away while a loop was running, or null.
    // The finishing loop replays exactly that drop, on that drop's own epoch, so a caller who
    // superseded it in the meantime is never handed a reconnect they did not want. Under _loopGate.
    private int? _turnedAwayDropEpoch;

    // Bumped by every caller-issued Connect/Disconnect/Dispose. The reconnect loop captures it
    // when it starts and re-checks before each step that touches device state; a change means
    // the caller has moved on and the loop must unwind. This is what keeps the loop from
    // re-opening a transport the caller just closed, without Disconnect() having to block on a
    // loop that may be calling back into it.
    private int _sessionEpoch;

    internal ReconnectSupervisor(IReconnectHost host) => _host = host;

    /// <summary>
    /// The policy for re-establishing a session after <see cref="DeviceState.Lost"/>.
    /// Never null — the device's public property rejects that before it reaches here.
    /// </summary>
    internal ReconnectOptions Options
    {
        get => _options;
        set => _options = value;
    }

    /// <summary>Whether a reconnect loop is running right now.</summary>
    internal bool IsRunning => Volatile.Read(ref _runningLoop) is not null;

    /// <summary>
    /// Stops any reconnect in progress. Safe to call at any time, including when nothing is
    /// reconnecting. The loop unwinds at its next checkpoint — it does not interrupt a connect
    /// attempt already in flight — and returns immediately rather than waiting for it.
    /// </summary>
    internal void Cancel()
    {
        try
        {
            Volatile.Read(ref _runningLoop)?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The loop finished and disposed its own token source. Nothing to cancel.
        }
    }

    /// <summary>
    /// Cancels any reconnect in progress <i>and</i> declares the session it was rebuilding
    /// obsolete, so the unwinding loop leaves the caller's new session strictly alone.
    /// </summary>
    /// <returns>The session epoch as this call left it: the caller's own.</returns>
    internal int Supersede()
    {
        var epoch = Interlocked.Increment(ref _sessionEpoch);
        Cancel();
        return epoch;
    }

    /// <summary>
    /// Records what has to be recorded at the instant a drop is detected, and reports the epoch
    /// that drop belongs to.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The epoch is read <i>before</i> the caller raises <see cref="DeviceState.Lost"/>,
    /// because a handler is free to call Connect or Disconnect synchronously from inside it; if
    /// it does, this drop must not start a reconnect for a session the caller has already moved
    /// on from.
    /// </para>
    /// <para>
    /// The snapshot is taken for the same reason: raising Lost runs consumer handlers
    /// synchronously on this thread, and a handler is entirely entitled to start tearing the
    /// device down — by which point what the session looked like is no longer recoverable. It is
    /// a no-op unless reconnect is enabled, so the default path does exactly what it did before.
    /// Skipped while a reconnect is already running: a drop during an attempt would otherwise
    /// overwrite the snapshot of the session being restored with the empty half-built one, and
    /// the loop would go on to restore nothing.
    /// </para>
    /// </remarks>
    /// <returns>The session epoch as it stood when the drop was detected.</returns>
    internal int PrepareForDrop()
    {
        var epochAtDrop = Volatile.Read(ref _sessionEpoch);

        if (Options.Enabled && !IsRunning)
        {
            try
            {
                _host.CaptureSessionSnapshot();
            }
            catch (Exception ex)
            {
                SafeLog(() => _host.Logger.LogWarning(
                    ex, "[Reconnect] Capturing the session state after a drop failed; the session cannot be restored."));
            }
        }

        return epochAtDrop;
    }

    /// <summary>
    /// Starts the reconnect loop on a background thread, if the policy allows one and none is
    /// already running.
    /// </summary>
    /// <remarks>
    /// Called from the transport's status callback, which runs on the reader loop or the
    /// liveness timer — so the work is handed to the thread pool rather than done inline.
    /// </remarks>
    /// <param name="expectedEpoch">
    /// The session epoch observed before the drop was announced. A mismatch means a caller
    /// connected or disconnected in the meantime — including from inside their own
    /// <c>StateChanged</c> handler — and this drop is no longer theirs to recover from.
    /// </param>
    internal void BeginIfEnabled(int expectedEpoch)
    {
        if (!Options.Enabled || !_host.HasTransport || _host.IsDisposed || _host.IsDisconnecting)
        {
            return;
        }

        // Only ever start from a device that is actually sitting on a lost connection with the
        // session it was lost from still current.
        if (_host.State != DeviceState.Lost || Volatile.Read(ref _sessionEpoch) != expectedEpoch)
        {
            return;
        }

        // One loop at a time. A failing attempt tears the transport down again, which can
        // produce another Lost; without this that would fork a second loop racing the first.
        var cts = new CancellationTokenSource();
        lock (_loopGate)
        {
            // Checked again inside the gate. A drop that passed the check above and was delayed
            // getting here may since have been superseded, and a newer session's drop may have
            // been recorded meanwhile; a stale drop must neither displace that record nor start
            // a loop. A newer drop can only be recorded after the epoch moved, so once this check
            // passes under the gate, nothing newer is waiting to be overwritten.
            if (Volatile.Read(ref _sessionEpoch) != expectedEpoch)
            {
                cts.Dispose();
                return;
            }

            if (_runningLoop is not null)
            {
                _turnedAwayDropEpoch = expectedEpoch;
                cts.Dispose();
                return;
            }

            Volatile.Write(ref _runningLoop, cts);
        }

        // The loop runs on the epoch the drop was detected on, never a fresh read: a Supersede
        // landing after the check above must leave this loop stale, and re-reading here would
        // adopt the caller's new epoch as the loop's own and rebuild a session they just closed.
        var epoch = expectedEpoch;
        var options = Options;

        // The unit a returning device has to be, read once, here (issue #1110). Nothing has
        // reconnected since the drop — this loop is the only thing that would, and it has not
        // started — so the device still describes the board that was lost. Read later, by an
        // attempt, it could describe whichever board an earlier attempt reached instead.
        var identityAtDrop = ReadCurrentIdentity();

        _ = CallerContextFree.Run(async () =>
        {
            var wasCanceled = false;
            int? turnedAwayDrop = null;

            try
            {
                await RunReconnectLoopAsync(options, epoch, identityAtDrop, cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The loop handles its own failures; anything escaping is a bug in it, and must
                // not become an unobserved task exception.
                SafeLog(() => _host.Logger.LogError(ex, "[Reconnect] The reconnect loop terminated unexpectedly."));
            }
            finally
            {
                wasCanceled = cts.IsCancellationRequested;

                lock (_loopGate)
                {
                    Volatile.Write(ref _runningLoop, null);
                    turnedAwayDrop = _turnedAwayDropEpoch;
                    _turnedAwayDropEpoch = null;
                }

                cts.Dispose();
            }

            // A drop that arrived while this loop ran was turned away by the single-flight guard,
            // stranding the device on Lost with nothing trying to bring it back. Pick it up, on
            // its own epoch: replaying on the current one would let a loop that merely went stale
            // (a Disconnect that superseded it before it could cancel anything) restart itself on
            // the caller's epoch, and BeginIfEnabled re-checks that the drop's session is still
            // current and still Lost. A cancelled loop suppresses only a drop from its own
            // session, which the cancellation was about; a drop from a newer session (a caller's
            // Connect cancelled this loop, then that connection dropped) has a policy nobody
            // cancelled. Exhausting the attempts settles on Failed, so it cannot retrigger.
            if (turnedAwayDrop is { } drop && !(wasCanceled && drop == epoch))
            {
                BeginIfEnabled(drop);
            }
        });
    }

    /// <summary>
    /// Attempts, with backoff, to rebuild the session that was just lost.
    /// </summary>
    /// <param name="options">
    /// The policy as it stood when the drop was detected. Assigning a new
    /// <see cref="ReconnectOptions"/> mid-flight therefore leaves this loop on the terms it
    /// started under and applies from the next drop; mutating the instance already assigned
    /// does reach it, since the loop holds that same object.
    /// </param>
    /// <param name="epoch">The session epoch at the time of the drop.</param>
    /// <param name="identityAtDrop">
    /// The unit the session was on, which a returning device has to match when
    /// <see cref="ReconnectOptions.RequireSameIdentity"/> is set.
    /// </param>
    /// <param name="cancellationToken">Cancelled by <see cref="Cancel"/>.</param>
    private async Task RunReconnectLoopAsync(
        ReconnectOptions options,
        int epoch,
        DeviceIdentity identityAtDrop,
        CancellationToken cancellationToken)
    {
        // Elapsed on the device's clock (issue #637): this is a duration reported to the
        // caller on ReconnectedEventArgs, and the backoff ladder below is counted in seconds,
        // so a test can walk a full ladder with a fake clock instead of waiting one out.
        var clock = _host.TimeProvider;
        var startedAt = clock.GetTimestamp();
        Exception? lastError = null;
        var attempt = 0;

        // Opens that failed on a listed port inside the replug budget. Free until the deadline, and
        // counted after it: a policy whose attempts they have used up ends there, and one with more
        // attempts goes on as it would without a replug wait.
        var freeOpenFailures = 0;

        int CountWithFreeOpens(int attemptsMade) =>
            (int)Math.Min(options.MaximumAttempts, (long)attemptsMade + freeOpenFailures);

        bool IsReplugWaitOver() => clock.GetElapsedTime(startedAt) >= options.ReplugTimeout;

        SafeLog(() => _host.Logger.LogInformation(
            "[Reconnect] Device '{DeviceName}' lost its connection; reconnecting (up to {MaxAttempts} attempt(s)).",
            _host.Name,
            options.MaximumAttempts));

        while (attempt < options.MaximumAttempts)
        {
            attempt++;
            var opened = false;

            if (IsSessionStale(epoch) || cancellationToken.IsCancellationRequested)
            {
                ReportReconnectStopped(epoch, attempt - 1, lastError, wasCanceled: true);
                return;
            }

            var delay = options.CalculateDelay(attempt);
            _host.RaiseReconnectAttempt(new ReconnectAttemptEventArgs(
                attempt, options.MaximumAttempts, delay, lastError));

            try
            {
                // Tear down what is left of the dead session first: the producer and consumer
                // are still bound to a stream that is gone, and Connect() only rebuilds them
                // once they have been nulled. Reported as Retrying, not Disconnected — nobody
                // asked for this teardown. Not when a handler of the event above, or another thread,
                // connected or disconnected meanwhile.
                _host.DisconnectCore(DeviceState.Retrying, () => !IsSessionStale(epoch));

                // A USB board that was unplugged takes its serial port with it. With a replug
                // wait set, an attempt does not try to open a port that is not there; it waits
                // for the port to come back, on one budget counted from the drop (issue #1110).
                // Before the backoff, not after it, so a port that stays gone ends the loop at the
                // deadline rather than a whole backoff interval past it. Once the port is back the
                // backoff still runs, which gives a board that has just enumerated time to boot.
                if (options.ReplugTimeout > TimeSpan.Zero
                    && !await WaitForEndpointAsync(options.ReplugTimeout, startedAt, epoch, cancellationToken)
                        .ConfigureAwait(false))
                {
                    lastError = new TimeoutException(
                        $"The serial port of device '{_host.Name}' did not come back within "
                        + $"{options.ReplugTimeout.TotalSeconds:0.#} s of the drop.");

                    // This attempt only waited, so it is not counted as one made.
                    ReportReconnectStopped(
                        epoch, CountWithFreeOpens(attempt - 1), lastError, wasCanceled: false);
                    return;
                }

                // The backoff must not carry a policy that the free opens have used up past the
                // deadline, where they count. A delay loses its part of a millisecond, so one more
                // is waited: the loop must wake after the deadline, not just before it.
                if (freeOpenFailures > 0 && CountWithFreeOpens(attempt - 1) >= options.MaximumAttempts)
                {
                    var untilDeadline = options.ReplugTimeout - clock.GetElapsedTime(startedAt)
                        + TimeSpan.FromMilliseconds(1);
                    delay = untilDeadline <= TimeSpan.Zero ? TimeSpan.Zero
                        : untilDeadline < delay ? untilDeadline
                        : delay;
                }

                if (IsSessionStale(epoch))
                {
                    ReportReconnectStopped(epoch, attempt, lastError, wasCanceled: true);
                    return;
                }

                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, clock, cancellationToken).ConfigureAwait(false);
                }

                if (IsSessionStale(epoch))
                {
                    ReportReconnectStopped(epoch, attempt, lastError, wasCanceled: true);
                    return;
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (freeOpenFailures > 0 && IsReplugWaitOver())
                {
                    var made = CountWithFreeOpens(attempt - 1);
                    freeOpenFailures = 0;
                    if (made >= options.MaximumAttempts)
                    {
                        ReportReconnectStopped(epoch, made, lastError, wasCanceled: false);
                        return;
                    }

                    attempt = made + 1;
                }

                _host.ConnectCore(epoch, () => !IsSessionStale(epoch));
                opened = true;

                // Connect() blocks for as long as opening the port takes, so a caller can — and
                // on a slow serial open, will — land squarely in the middle of it. There is now
                // a live transport and a running reader that this loop built, so bailing out
                // here is not enough on its own: if the caller wants the device down, the
                // session has to be taken back down with it.
                if (AbandonIfSuperseded(epoch, attempt, lastError))
                {
                    return;
                }

                // Before initialization, which stops a running stream and sets the power state
                // and stream format, so a board that is not the lost one is asked which unit it
                // is and nothing else (issue #1110). A mismatch fails this attempt like any other
                // failure; the next one may find the right board back on the port.
                // A device pinned to that same serial already checks it before setup (#1196).
                // Do not request a second full status reply from the board in that case.
                if (options.RequireSameIdentity && !_host.InitializationVerifiesIdentity(identityAtDrop))
                {
                    var reported = await _host.ReadIdentityAsync(identityAtDrop, cancellationToken)
                        .ConfigureAwait(false);
                    if (!identityAtDrop.Matches(reported))
                    {
                        throw new DeviceIdentityMismatchException(_host.Name, identityAtDrop, reported);
                    }
                }

                await _host.InitializeAsync(cancellationToken).ConfigureAwait(false);

                var streamingResumed = await _host.RestoreSessionSnapshotAsync(
                    options, cancellationToken).ConfigureAwait(false);

                // Same again before declaring victory: initialization and restore are several
                // seconds of SCPI round-trips, and a session the caller has since disowned must
                // not be handed to them as a successful reconnect.
                if (AbandonIfSuperseded(epoch, attempt, lastError))
                {
                    return;
                }

                SafeLog(() => _host.Logger.LogInformation(
                    "[Reconnect] Device '{DeviceName}' reconnected on attempt {Attempt}.", _host.Name, attempt));

                _host.RaiseReconnected(new ReconnectedEventArgs(
                    attempt, clock.GetElapsedTime(startedAt), streamingResumed));
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ReportReconnectStopped(epoch, attempt, lastError, wasCanceled: true);
                return;
            }
            catch (Exception ex)
            {
                lastError = ex;
                SafeLog(() => _host.Logger.LogWarning(
                    ex,
                    "[Reconnect] Attempt {Attempt} of {MaxAttempts} to reconnect device '{DeviceName}' failed.",
                    attempt,
                    options.MaximumAttempts,
                    _host.Name));

                // A port that was still listed when the attempt began can vanish under it: the
                // system can report the drop before it removes the port. That attempt never
                // reached a board, so with a replug wait set it does not count, and the next pass
                // waits for the port within what is left of the budget instead of spending the
                // last attempt on a port that is not there (issue #1110). That holds also when the
                // open succeeded, because a port can still open while its board is already gone.
                // Only inside the budget:
                // past the deadline every failure counts, so a port that flickers cannot keep the
                // loop alive.
                //
                // Windows can keep the name of an unplugged port in its list for as long as the
                // cable is out (issue #1227), so there a failed open on a listed port is what a
                // missing board looks like. It is free too, with a pause before the next one,
                // because opening such a port can fail at once.
                if (options.ReplugTimeout > TimeSpan.Zero)
                {
                    var presence = ObserveEndpoint();
                    var remaining = options.ReplugTimeout - clock.GetElapsedTime(startedAt);

                    if (remaining > TimeSpan.Zero && presence == false)
                    {
                        attempt--;
                    }
                    else if (remaining > TimeSpan.Zero && presence == true && !opened)
                    {
                        attempt--;
                        freeOpenFailures++;

                        try
                        {
                            await Task.Delay(
                                remaining < OpenRetryPause ? remaining : OpenRetryPause,
                                clock,
                                cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            ReportReconnectStopped(epoch, attempt, lastError, wasCanceled: true);
                            return;
                        }
                    }

                    if (IsReplugWaitOver())
                    {
                        attempt = CountWithFreeOpens(attempt);
                        freeOpenFailures = 0;
                    }
                }
            }
        }

        ReportReconnectStopped(epoch, attempt, lastError, wasCanceled: false);
    }

    /// <summary>
    /// Waits for the transport's endpoint — a USB serial port — to be present, polling every
    /// <see cref="EndpointPollInterval"/> on the device's clock, until
    /// <paramref name="replugTimeout"/> has passed since <paramref name="loopStartedAt"/>.
    /// </summary>
    /// <returns>
    /// <c>true</c> to go on with the attempt: the endpoint is present, cannot be observed (a TCP
    /// transport, or a probe that fails), or the session went stale while waiting, which the
    /// caller's own staleness check then reports. <c>false</c> when the budget ran out with the
    /// endpoint still absent.
    /// </returns>
    /// <exception cref="OperationCanceledException">The loop was cancelled while waiting.</exception>
    private async Task<bool> WaitForEndpointAsync(
        TimeSpan replugTimeout,
        long loopStartedAt,
        int epoch,
        CancellationToken cancellationToken)
    {
        var clock = _host.TimeProvider;
        var loggedWait = false;

        while (true)
        {
            // Only a definite "absent" waits. A probe that cannot answer is no evidence the port
            // is gone, and treating it as gone would stall a reconnect that could have worked.
            if (!ObservedEndpointGone() || IsSessionStale(epoch))
            {
                return true;
            }

            var remaining = replugTimeout - clock.GetElapsedTime(loopStartedAt);
            if (remaining <= TimeSpan.Zero)
            {
                return false;
            }

            if (!loggedWait)
            {
                loggedWait = true;
                SafeLog(() => _host.Logger.LogInformation(
                    "[Reconnect] The serial port of device '{DeviceName}' is gone; waiting up to {RemainingSeconds:0.#} s for it to come back.",
                    _host.Name,
                    remaining.TotalSeconds));
            }

            var pause = remaining < EndpointPollInterval ? remaining : EndpointPollInterval;
            await Task.Delay(pause, clock, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether the transport's endpoint is definitely gone right now. A probe that cannot answer,
    /// or throws, is no evidence of that.
    /// </summary>
    private bool ObservedEndpointGone() => ObserveEndpoint() == false;

    /// <summary>
    /// Whether the transport's endpoint is listed right now, or null when that cannot be told.
    /// </summary>
    private bool? ObserveEndpoint()
    {
        try
        {
            return _host.IsEndpointPresent();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// The pause after an open that failed on a port the system still lists, before the backoff of
    /// the next attempt. It keeps a policy with no backoff from opening such a port in a tight loop.
    /// </summary>
    internal static readonly TimeSpan OpenRetryPause = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How often <see cref="WaitForEndpointAsync"/> looks for a port that has gone. Four times
    /// a second puts a board back in use within a quarter-second of the system listing its port
    /// again, and the probe is a file check on macOS and Linux and a cached enumeration
    /// elsewhere, so it costs next to nothing.
    /// </summary>
    internal static readonly TimeSpan EndpointPollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// The device's identity at the moment of the call, or <see cref="DeviceIdentity.Empty"/> if
    /// reading it failed — which <see cref="DeviceIdentity.Matches"/> treats as "cannot confirm",
    /// so a failure here can only refuse a reconnect, never wave through the wrong board.
    /// </summary>
    private DeviceIdentity ReadCurrentIdentity()
    {
        try
        {
            return _host.CurrentIdentity;
        }
        catch (Exception ex)
        {
            SafeLog(() => _host.Logger.LogWarning(
                ex, "[Reconnect] Reading the device's identity after a drop failed; it cannot be confirmed on reconnect."));
            return DeviceIdentity.Empty;
        }
    }

    /// <summary>
    /// Checks whether a caller has superseded the session this loop is rebuilding and, if so,
    /// unwinds whatever the loop has already brought up before reporting that it stopped.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Called at the points where the loop is holding a live session of its own making — after
    /// <see cref="IReconnectHost.ConnectCore"/>, and again once initialization and restore are
    /// done. Both are preceded by long blocking work, which is exactly when a caller's
    /// <c>Disconnect</c> lands, so a check beforehand cannot substitute for this one.
    /// </para>
    /// <para>
    /// What "unwind" means depends on what the caller wanted, which is why the epoch alone is
    /// not enough to decide it. After a <c>Disconnect</c> or a disposal the live session is the
    /// loop's own doing and is torn straight back down — leaving it up is a device the caller
    /// closed quietly coming back to life. After a caller's own <c>Connect</c> the session
    /// belongs to them, and tearing it down would be the same bug in reverse, so it is left
    /// alone and only logged.
    /// </para>
    /// </remarks>
    /// <returns><c>true</c> if the loop must stop.</returns>
    private bool AbandonIfSuperseded(int epoch, int attempt, Exception? lastError)
    {
        if (!IsSessionStale(epoch))
        {
            return false;
        }

        bool CallerWantsItDown() => _host.CallerWantsDisconnected || _host.IsDisposed;

        if (CallerWantsItDown())
        {
            SafeLog(() => _host.Logger.LogInformation(
                "[Reconnect] Device '{DeviceName}' was disconnected while a reconnect attempt was in flight; "
                + "closing the connection the attempt had established.",
                _host.Name));

            try
            {
                _host.DisconnectCore(DeviceState.Disconnected, CallerWantsItDown);
            }
            catch (Exception ex)
            {
                // Best-effort unwind of an abandoned attempt. A transport already disposed out
                // from under us can throw here, and there is nothing left to salvage by
                // letting that escape into the loop's retry logic.
                SafeLog(() => _host.Logger.LogDebug(
                    ex, "[Reconnect] Closing the abandoned reconnect attempt's connection failed."));
            }
        }
        else
        {
            SafeLog(() => _host.Logger.LogWarning(
                "[Reconnect] Device '{DeviceName}' was reconnected by its caller while an automatic "
                + "reconnect attempt was in flight; leaving the caller's connection alone.",
                _host.Name));
        }

        ReportReconnectStopped(epoch, attempt, lastError, wasCanceled: true);
        return true;
    }

    /// <summary>
    /// True once a caller-issued connect, disconnect or disposal has superseded the session the
    /// reconnect loop was started for.
    /// </summary>
    /// <remarks>
    /// Deliberately does not consult the device's <c>_isDisconnecting</c> flag: the loop's own
    /// teardown between attempts sets that flag, so reading it here would make the loop consider
    /// itself stale. A caller-issued <c>Disconnect</c> bumps the epoch before it sets the flag,
    /// which is what this actually needs to see.
    /// </remarks>
    private bool IsSessionStale(int epoch) =>
        _host.IsDisposed || Volatile.Read(ref _sessionEpoch) != epoch;

    /// <summary>
    /// Settles the device after a reconnect loop that did not restore the session, and reports
    /// why.
    /// </summary>
    /// <remarks>
    /// Exhausting the attempts is terminal and loud: <see cref="DeviceState.Failed"/>, a
    /// logged error, and an <c>ErrorOccurred</c> raise. Being cancelled is neither — the caller
    /// asked for it — so the device is simply left reporting <see cref="DeviceState.Lost"/>,
    /// which is the truth. Neither touches the device's state at all once the session is stale,
    /// since by then the state belongs to whatever the caller did next.
    /// </remarks>
    private void ReportReconnectStopped(int epoch, int attemptsMade, Exception? lastError, bool wasCanceled)
    {
        if (!IsSessionStale(epoch))
        {
            // An attempt can fail after the transport is back up (a re-initialization that
            // times out, say), so tear the half-built session down rather than leaving a live
            // handle and a running reader behind a terminal state.
            try
            {
                _host.DisconnectCore(
                    wasCanceled ? DeviceState.Lost : DeviceState.Failed,
                    () => !IsSessionStale(epoch));
            }
            catch (Exception ex)
            {
                // The system can refuse to close a port whose board is gone. The state is set by then,
                // and the caller still has to hear that nothing tries to reconnect any more.
                SafeLog(() => _host.Logger.LogWarning(
                    ex, "[Reconnect] Closing the connection of device '{DeviceName}' after the last attempt failed.", _host.Name));
            }
        }

        if (wasCanceled)
        {
            SafeLog(() => _host.Logger.LogInformation(
                "[Reconnect] Reconnection of device '{DeviceName}' was cancelled after {AttemptsMade} attempt(s).",
                _host.Name,
                attemptsMade));
        }
        else
        {
            SafeLog(() => _host.Logger.LogError(
                lastError,
                "[Reconnect] Device '{DeviceName}' could not be reconnected after {AttemptsMade} attempt(s); giving up.",
                _host.Name,
                attemptsMade));

            // Terminal failure has to be impossible to miss, so it goes to the device error
            // surface as well as to this group's own event (issue #379 / #378).
            _host.RaiseDeviceError(
                DeviceErrorSource.Reconnect,
                new DeviceReconnectFailedException(_host.Name, attemptsMade, lastError));
        }

        _host.RaiseReconnectFailed(new ReconnectFailedEventArgs(attemptsMade, lastError, wasCanceled));
    }
}
