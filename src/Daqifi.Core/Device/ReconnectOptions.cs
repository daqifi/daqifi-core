using Daqifi.Core.Internal;

namespace Daqifi.Core.Device;

/// <summary>
/// Policy for automatically re-establishing a session after
/// <see cref="DeviceState.Lost"/> (issue #379). Assign to
/// <see cref="DaqifiDevice.ReconnectOptions"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Off by default.</b> A freshly constructed instance has <see cref="Enabled"/> set to
/// <c>false</c>, which is exactly the behaviour a device has always had: a drop is reported as
/// <see cref="DeviceState.Lost"/> and nothing else happens. Reconnect has to be asked for.
/// </para>
/// <para>
/// The shape mirrors <see cref="Communication.Transport.ConnectionRetryOptions"/>, which governs
/// the <em>initial</em> connect, so the two read the same way. They are separate settings for
/// separate moments: that one retries a connect the caller asked for, this one retries a session
/// the caller never asked to lose.
/// </para>
/// </remarks>
public class ReconnectOptions
{
    private int _maxAttempts = 5;
    private TimeSpan _initialDelay = TimeSpan.FromSeconds(1);
    private TimeSpan _maxDelay = TimeSpan.FromSeconds(30);
    private double _backoffMultiplier = 2.0;
    private TimeSpan _replugTimeout = TimeSpan.Zero;

    /// <summary>
    /// Gets or sets a value indicating whether a lost connection is reconnected automatically.
    /// Default is <c>false</c> — reconnect is opt-in.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Gets or sets how many reconnect attempts are made before giving up. Default is 5.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when the value is less than 1.</exception>
    public int MaximumAttempts
    {
        get => _maxAttempts;
        set
        {
            RetryPolicyGuard.RequireAtLeastOneAttempt(
                value, nameof(MaximumAttempts), "At least one reconnect attempt must be allowed.");
            _maxAttempts = value;
        }
    }

    /// <summary>
    /// Gets or sets the wait before the <em>first</em> reconnect attempt. Default is 1 second.
    /// </summary>
    /// <remarks>
    /// There is always a wait before the first attempt, unlike
    /// <see cref="Communication.Transport.ConnectionRetryOptions"/>: at the instant a drop is
    /// detected the endpoint is, by definition, gone. A serial port that has just been unplugged
    /// has not finished disappearing from the OS yet, let alone come back.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when the value is negative.</exception>
    public TimeSpan InitialDelay
    {
        get => _initialDelay;
        set
        {
            RetryPolicyGuard.RequireNonNegativeDelay(value, nameof(InitialDelay));
            _initialDelay = value;
        }
    }

    /// <summary>
    /// Gets or sets the ceiling the backoff grows to. Default is 30 seconds.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when the value is negative.</exception>
    public TimeSpan MaximumDelay
    {
        get => _maxDelay;
        set
        {
            RetryPolicyGuard.RequireNonNegativeDelay(value, nameof(MaximumDelay));
            _maxDelay = value;
        }
    }

    /// <summary>
    /// Gets or sets the factor each successive delay is multiplied by. Default is 2.0; 1.0 gives a
    /// fixed delay.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when the value is less than 1.</exception>
    public double BackoffMultiplier
    {
        get => _backoffMultiplier;
        set
        {
            RetryPolicyGuard.RequireGrowingBackoffMultiplier(value, nameof(BackoffMultiplier));
            _backoffMultiplier = value;
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether a stream that was running when the connection
    /// dropped is restarted once the session is back. Default is <c>true</c>.
    /// </summary>
    /// <remarks>
    /// Set to <c>false</c> to restore the channel configuration but leave the device idle — useful
    /// when the consumer wants to decide for itself whether resuming acquisition still makes sense
    /// after an outage of unknown length.
    /// </remarks>
    public bool ResumeStreaming { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether a reconnect is accepted only when the device that
    /// answers is the one that was lost (issue #1110). Default is <c>false</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When <c>true</c>, each attempt first asks the board that answers which unit it is — a status
    /// request, then <c>*IDN?</c> when that is not answered, and nothing else — and compares that <see cref="DeviceIdentity"/> with the identity
    /// the session had when the connection dropped, <em>before</em> it initializes the board. A
    /// board that is not the same unit — another board plugged into the same USB port, say — fails
    /// the attempt with a <see cref="DeviceIdentityMismatchException"/> and is left as it was: its
    /// stream is not stopped, its power state and stream format are not changed, the lost session's
    /// channels are not configured on it, and <see cref="DaqifiDevice.Metadata"/> still describes
    /// the lost board. The loop then goes on to its next attempt, so putting the right board back
    /// still recovers, and if the attempts run out, <see cref="DaqifiDevice.ReconnectFailed"/>
    /// carries the mismatch as its last error. A board that answers neither fails the
    /// attempt with a <see cref="TimeoutException"/>.
    /// </para>
    /// <para>
    /// The comparison follows <see cref="DeviceIdentity.Matches"/>: the serial number decides when
    /// both sides report one, then the MAC address, with the firmware's all-zero placeholder MAC
    /// counting as none. It fails closed. If the session's identity was never known (the device
    /// was not initialized before the drop), or the board that answers reports no identity, the
    /// attempt fails rather than taking an unverified board for the lost one.
    /// </para>
    /// </remarks>
    public bool RequireSameIdentity { get; set; }

    /// <summary>
    /// Gets or sets how long, from the drop, the reconnect loop waits for a USB serial port that
    /// has disappeared to come back (issue #1110). Default is <see cref="TimeSpan.Zero"/>: no
    /// waiting, every attempt runs on the backoff ladder as before.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Unplugging a board removes its serial port from the system, and plugging it back in can
    /// take far longer to bring the port back than the backoff ladder lasts. With a wait set, an
    /// attempt that finds the port gone does not try to open it and fail: it waits for the port to
    /// be listed again, then runs its backoff delay and connects. Waiting does not use up attempts,
    /// and neither does an attempt that fails because the port vanished under it (the system can
    /// report the drop before it removes the port).
    /// </para>
    /// <para>
    /// Windows can keep the name of an unplugged port in its list while the cable is out, so an
    /// open that fails on a listed port does not use up an attempt either while the wait lasts
    /// (issue #1227). When the wait ends, those opens count: a policy whose
    /// <see cref="MaximumAttempts"/> they have reached gives up then. An attempt that opened the
    /// port and failed later counts, unless the port has vanished by then.
    /// </para>
    /// <para>
    /// The wait is one budget for the whole loop, counted from the drop. If the port is still gone
    /// when it runs out, the loop gives up and reports a <see cref="TimeoutException"/> as the last
    /// error. It has no effect where the port cannot be observed — a WiFi (TCP) connection, or a
    /// serial port the system did not list under the name it was opened with — and attempts there
    /// run as if no wait were set. Pair it with
    /// <see cref="RequireSameIdentity"/> so that the board that comes back on the port is checked
    /// to be the one that left.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when the value is negative.</exception>
    public TimeSpan ReplugTimeout
    {
        get => _replugTimeout;
        set
        {
            RetryPolicyGuard.RequireNonNegativeDelay(value, nameof(ReplugTimeout));
            _replugTimeout = value;
        }
    }

    /// <summary>
    /// A policy that never reconnects. Identical to a default-constructed instance; named for
    /// callers that want to say so explicitly.
    /// </summary>
    public static ReconnectOptions Disabled => new();

    /// <summary>
    /// A reasonable enabled policy: five attempts, 1 s growing to 30 s, resuming an active stream.
    /// </summary>
    public static ReconnectOptions Default => new() { Enabled = true };

    /// <summary>
    /// A policy for links that blip briefly and often — six quick attempts inside about 10 seconds.
    /// </summary>
    public static ReconnectOptions Fast => new()
    {
        Enabled = true,
        MaximumAttempts = 6,
        InitialDelay = TimeSpan.FromMilliseconds(500),
        MaximumDelay = TimeSpan.FromSeconds(4),
        BackoffMultiplier = 1.5
    };

    /// <summary>
    /// A policy for unattended long runs: keeps trying for roughly ten minutes before giving up.
    /// </summary>
    public static ReconnectOptions Resilient => new()
    {
        Enabled = true,
        MaximumAttempts = 15,
        InitialDelay = TimeSpan.FromSeconds(2),
        MaximumDelay = TimeSpan.FromSeconds(60),
        BackoffMultiplier = 2.0
    };

    /// <summary>
    /// Calculates how long to wait before attempt <paramref name="attemptNumber"/>.
    /// </summary>
    /// <param name="attemptNumber">The 1-based attempt number.</param>
    /// <returns>
    /// <see cref="InitialDelay"/> multiplied by <see cref="BackoffMultiplier"/> once per attempt
    /// already made, capped at <see cref="MaximumDelay"/>. Always <see cref="TimeSpan.Zero"/> when
    /// <see cref="InitialDelay"/> is zero, however many attempts have been made.
    /// </returns>
    public TimeSpan CalculateDelay(int attemptNumber)
    {
        // Zero in, zero out. A caller who asked for immediate retries must get them at every
        // attempt number: multiplying zero by the growing backoff factor is still zero, right up
        // until that factor overflows Math.Pow to infinity, where 0 × ∞ is NaN and the arithmetic
        // below would hand back MaximumDelay — the exact opposite of the configured policy.
        if (InitialDelay == TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        // MaximumDelay is a ceiling on every wait, including the first: a policy whose MaximumDelay is
        // below its InitialDelay means what it says rather than exempting attempt 1.
        if (attemptNumber <= 1)
        {
            return InitialDelay < MaximumDelay ? InitialDelay : MaximumDelay;
        }

        var delayMs = InitialDelay.TotalMilliseconds * Math.Pow(BackoffMultiplier, attemptNumber - 1);

        // Math.Pow overflows to +Infinity for a large enough attempt count. With a positive
        // InitialDelay the product is then +Infinity too, and Math.Min yields MaximumDelay — the
        // intended cap. NaN is unreachable from here now that a zero InitialDelay returns above
        // and BackoffMultiplier rejects NaN, so this is a backstop against a future relaxation of
        // either, not a live path.
        if (double.IsNaN(delayMs))
        {
            return MaximumDelay;
        }

        return TimeSpan.FromMilliseconds(Math.Min(delayMs, MaximumDelay.TotalMilliseconds));
    }
}
