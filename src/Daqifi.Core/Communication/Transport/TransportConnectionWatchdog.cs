using Daqifi.Core.Internal;

namespace Daqifi.Core.Communication.Transport;

/// <summary>
/// Shared drop-detection logic for stream transports. Decides when an established connection
/// should be declared lost and raises that decision exactly once per armed cycle.
/// </summary>
/// <remarks>
/// <para>
/// Two independent signals feed the decision, mirroring the two ways a transport learns its device
/// is gone (issue #382):
/// </para>
/// <list type="number">
/// <item><description>
/// <b>I/O fault escalation.</b> The reader/writer loop reports failures through
/// <see cref="ITransportHealthSink"/>; <see cref="ConsecutiveFaultThreshold"/> consecutive
/// failures with no successful transfer in between mean the link is gone rather than glitching.
/// A single successful read resets the run, so a recoverable blip never disconnects.
/// </description></item>
/// <item><description>
/// <b>Presence polling.</b> An optional periodic probe (for serial: "is this port still
/// enumerated?") bounds detection latency for an idle connection that is not producing read
/// failures because nothing is being read. <see cref="PresenceMissThreshold"/> consecutive misses
/// are required so a single hiccup in the enumeration cannot tear down a live connection.
/// </description></item>
/// </list>
/// <para>
/// Both live here rather than in each transport so the idempotency — a connection is declared lost
/// once, whichever signal wins the race — is implemented in one place.
/// </para>
/// </remarks>
internal sealed class TransportConnectionWatchdog : IDisposable
{
    /// <summary>
    /// Number of consecutive I/O failures, with no successful transfer in between, that mean the
    /// connection is gone rather than glitching.
    /// </summary>
    /// <remarks>
    /// The reader loop backs off 100 ms after a failed read, so five failures is roughly half a
    /// second of an unbrokenly failing stream — long enough that a one-off fault cannot trip it,
    /// short enough that a real drop is reported effectively immediately while traffic is flowing.
    /// </remarks>
    internal const int ConsecutiveFaultThreshold = 5;

    /// <summary>
    /// Number of consecutive presence-probe misses required before the connection is declared lost.
    /// </summary>
    internal const int PresenceMissThreshold = 2;

    /// <summary>
    /// Default cadence for presence polling. With <see cref="PresenceMissThreshold"/> this bounds
    /// detection of a silent drop at roughly three seconds (two intervals plus up to one interval
    /// of phase between the drop and the next poll).
    /// </summary>
    internal static readonly TimeSpan DefaultPresencePollInterval = TimeSpan.FromSeconds(1);

    private readonly Action<Exception, object> _onConnectionLost;
    private readonly string _description;
    private readonly Lock _timerLock = new();

    /// <summary>
    /// The session (the transport's handle for one connection) this watchdog is armed for, or
    /// <c>null</c> while disarmed. Taking it back to <c>null</c> is the one-shot gate: whichever
    /// signal wins the race does it, every later signal finds nothing, and the winner hands the
    /// transport the session it took, so a loss detected for one connection can never be applied
    /// to the connection that replaced it.
    /// </summary>
    private Session? _armedSession;
    private int _presenceMisses;
    private int _pollInFlight;
    private Timer? _presenceTimer;
    private Func<bool>? _presenceProbe;
    private string _presenceLostMessage = string.Empty;
    private bool _disposed;

    /// <summary>
    /// Initializes a new watchdog.
    /// </summary>
    /// <param name="description">
    /// How the transport describes itself in the exception attached to a loss, e.g.
    /// <c>"Serial transport (/dev/cu.usbmodem1101)"</c>.
    /// </param>
    /// <param name="onConnectionLost">
    /// Invoked at most once per armed cycle when the connection is declared lost, with the session
    /// that cycle was armed for. Invoked on the reporting thread (a reader/writer loop) or on a
    /// timer thread, never with an internal lock held.
    /// </param>
    public TransportConnectionWatchdog(string description, Action<Exception, object> onConnectionLost)
    {
        _description = description ?? throw new ArgumentNullException(nameof(description));
        _onConnectionLost = onConnectionLost ?? throw new ArgumentNullException(nameof(onConnectionLost));
    }

    /// <summary>
    /// Gets a value indicating whether a connection loss can still be signalled.
    /// </summary>
    public bool IsArmed => Volatile.Read(ref _armedSession) is not null;

    /// <summary>
    /// The session this watchdog is armed for, or <c>null</c> while disarmed. A detector that
    /// reports later (<see cref="DeclareLost"/>) reads it when it observes the connection, so its
    /// verdict lands only on that connection.
    /// </summary>
    public object? ArmedSession => CurrentSession?.Handle;

    internal Session? CurrentSession => Volatile.Read(ref _armedSession);

    /// <summary>
    /// One per Arm. A reader that completes late can neither increment nor reset the
    /// replacement connection's fault count. Disarm, presence loss and a writer fault
    /// are visible to the reader without callbacks, waits or a lock on each read.
    /// </summary>
    internal sealed class Session(TransportConnectionWatchdog owner, object handle) : ITransportHealthSink
    {
        private int _consecutiveFaults;

        internal object Handle { get; } = handle;

        internal bool IsActive => ReferenceEquals(owner.CurrentSession, this);

        public void ReportIoFault(Exception error)
        {
            if (Interlocked.Increment(ref _consecutiveFaults) >= ConsecutiveFaultThreshold)
            {
                owner.SignalConnectionLost(this, new TransportNotConnectedException(
                    $"{owner._description} saw {ConsecutiveFaultThreshold} consecutive I/O failures with no " +
                    "successful transfer in between; the connection is treated as lost.",
                    error));
            }
        }

        public void ReportIoSuccess()
        {
            if (Volatile.Read(ref _consecutiveFaults) != 0)
            {
                Interlocked.Exchange(ref _consecutiveFaults, 0);
            }
        }

        internal void ReportStreamClosed(Exception error) =>
            owner.SignalConnectionLost(this, new TransportNotConnectedException(
                $"{owner._description}: the stream closed.", error));
    }

    /// <summary>
    /// Gets a value indicating whether presence polling is currently running.
    /// </summary>
    public bool IsPollingPresence
    {
        get
        {
            lock (_timerLock)
            {
                return _presenceTimer != null;
            }
        }
    }

    /// <summary>
    /// Arms the watchdog after a successful connect, clearing any state left by a previous cycle.
    /// </summary>
    /// <param name="session">
    /// The transport's handle for the connection just established. A loss is reported with it.
    /// </param>
    public void Arm(object session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_timerLock)
        {
            // Reset with the session, under the lock a presence poll commits its verdict under,
            // so a poll still running for the previous session cannot count against this one.
            _presenceMisses = 0;
            Volatile.Write(ref _armedSession, new Session(this, session));
        }
    }

    /// <summary>
    /// Disarms the watchdog and stops presence polling. Used for an intentional disconnect, where
    /// the transport reports <c>Disconnected</c> itself and a concurrent in-flight poll or read
    /// failure must not also report a loss.
    /// </summary>
    public void Disarm()
    {
        Timer? timer;
        lock (_timerLock)
        {
            Volatile.Write(ref _armedSession, null);
            timer = _presenceTimer;
            _presenceTimer = null;
        }

        timer?.Dispose();
        Volatile.Write(ref _presenceMisses, 0);
    }

    /// <summary>
    /// Starts polling <paramref name="probe"/> for the continued presence of the underlying device.
    /// No-ops when the watchdog is not armed or <paramref name="interval"/> is not positive.
    /// </summary>
    /// <param name="probe">Returns <c>true</c> while the device is still present.</param>
    /// <param name="lostMessage">Message for the exception attached to a presence-driven loss.</param>
    /// <param name="interval">Polling cadence.</param>
    public void StartPresencePolling(Func<bool> probe, string lostMessage, TimeSpan interval)
    {
        ArgumentNullException.ThrowIfNull(probe);

        if (interval <= TimeSpan.Zero)
        {
            return;
        }

        lock (_timerLock)
        {
            // Checked under the timer lock: a loss signalled between an unlocked check and the
            // timer being created would stop polling first and leave this timer running on a
            // disarmed watchdog, ready to probe on behalf of whatever session is armed next.
            if (_disposed || !IsArmed)
            {
                return;
            }

            _presenceProbe = probe;
            _presenceLostMessage = lostMessage;
            Volatile.Write(ref _presenceMisses, 0);

            _presenceTimer?.Dispose();
            _presenceTimer = CallerContextFree.CreateTimer(_ => PollPresence(), interval, interval);
        }
    }

    /// <summary>
    /// Stops presence polling, leaving the armed state untouched.
    /// </summary>
    public void StopPresencePolling()
    {
        lock (_timerLock)
        {
            _presenceTimer?.Dispose();
            _presenceTimer = null;
        }
    }

    /// <summary>
    /// Records a failed read or write. Declares the connection lost once
    /// <see cref="ConsecutiveFaultThreshold"/> failures have occurred with no successful transfer
    /// in between.
    /// </summary>
    /// <param name="error">The exception the failed operation raised.</param>
    public void RecordFault(Exception error) => CurrentSession?.ReportIoFault(error);

    /// <summary>
    /// Declares the armed connection lost at once, for a signal that is already conclusive on its
    /// own, such as a confirmed stream closure or an unanswered console keep-alive.
    /// </summary>
    /// <param name="error">Why the connection is treated as lost.</param>
    /// <param name="session">
    /// The session (<see cref="ArmedSession"/>) the signal was observed on. Nothing is signalled
    /// when that session has been replaced or disarmed since: the verdict is about the old
    /// connection and must not take down the one that replaced it.
    /// </param>
    public void DeclareLost(Exception error, object session)
    {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(session);

        var current = CurrentSession;
        if (current != null && ReferenceEquals(current.Handle, session))
        {
            SignalConnectionLost(current, error);
        }
    }

    /// <summary>
    /// Records a successful read or write, clearing the current failure run.
    /// </summary>
    public void RecordSuccess() => CurrentSession?.ReportIoSuccess();

    /// <summary>
    /// Runs one presence probe. Exposed for tests so the polling decision can be exercised without
    /// waiting on a timer.
    /// </summary>
    internal void PollPresence()
    {
        // A probe that runs long (an enumeration that blocks) must not stack callbacks.
        if (Interlocked.Exchange(ref _pollInFlight, 1) != 0)
        {
            return;
        }

        // The session this poll speaks for, read before the probe runs: if the connection is
        // replaced while the probe runs, the verdict is about the old one and must not land on
        // the new one — not as a loss, and not as a miss counted toward the new one's threshold.
        var session = Volatile.Read(ref _armedSession);
        try
        {
            if (session is null)
            {
                return;
            }

            var probe = _presenceProbe;
            if (probe == null)
            {
                return;
            }

            var present = probe();

            int misses;
            lock (_timerLock)
            {
                if (!ReferenceEquals(Volatile.Read(ref _armedSession), session))
                {
                    return;
                }

                if (present)
                {
                    _presenceMisses = 0;
                    return;
                }

                misses = ++_presenceMisses;
            }

            if (misses < PresenceMissThreshold)
            {
                return;
            }

            SignalConnectionLost(session, new TransportNotConnectedException(_presenceLostMessage));
        }
        catch
        {
            // A probe that throws is a failure to observe, not evidence of a drop: never let it
            // disconnect a healthy transport, and never let it kill the timer thread. Probes are
            // required to surface "could not answer" this way rather than returning false, which
            // would be indistinguishable from the device having actually gone.
            //
            // Clearing the run matters as much as not incrementing it. The threshold is about
            // CONSECUTIVE observed absences; letting a miss survive an exception would make
            // "absent, could-not-observe, absent" satisfy a two-miss threshold that never actually
            // saw the port absent twice in a row.
            lock (_timerLock)
            {
                if (ReferenceEquals(Volatile.Read(ref _armedSession), session))
                {
                    _presenceMisses = 0;
                }
            }
        }
        finally
        {
            Volatile.Write(ref _pollInFlight, 0);
        }
    }

    /// <summary>
    /// Declares <paramref name="session"/> lost, at most once per armed cycle.
    /// </summary>
    private void SignalConnectionLost(Session session, Exception error)
    {
        // Disarm and signal in one step, and only for the session the detector observed.
        // Whichever detector gets here first owns the notification; the other, or one that
        // observed a session since replaced, finds nothing to take and returns. The session's
        // presence timer is detached in the same locked step: Arm and StartPresencePolling take
        // this lock too, so the timer taken here can only be the lost session's, never one a
        // reconnect has started since.
        Timer? timer;
        lock (_timerLock)
        {
            if (!ReferenceEquals(Volatile.Read(ref _armedSession), session))
            {
                return;
            }

            Volatile.Write(ref _armedSession, null);
            timer = _presenceTimer;
            _presenceTimer = null;
        }

        timer?.Dispose();
        _onConnectionLost(error, session.Handle);
    }

    /// <summary>
    /// Disposes the watchdog, stopping presence polling.
    /// </summary>
    public void Dispose()
    {
        lock (_timerLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _presenceTimer?.Dispose();
            _presenceTimer = null;
        }

        Volatile.Write(ref _armedSession, null);
    }
}
