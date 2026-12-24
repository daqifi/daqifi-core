using System.Collections.Concurrent;

namespace Daqifi.Core.Communication.Transport;

/// <summary>
/// Which serial ports a discovery probe has open, for the whole process. A finder claims a port
/// before it probes it, and a connect waits for the claim to end before it opens the port.
/// </summary>
/// <remarks>
/// <para>
/// A port is CLAIMED (atomically, via <see cref="GetOrAdd"/>) before its probe starts and released
/// when the probe completes, so at most one probe can ever be in flight or abandoned per port across
/// ALL finder instances — the desktop apps sweep every 2-3s and the MCP DaqifiAgent constructs a
/// fresh finder per call, so without this a port whose <c>SerialPort.Open()</c> wedges in
/// uncancellable native I/O would leak one blocked thread-pool thread per sweep/call (issue #294).
/// </para>
/// <para>
/// Lifecycle: claim -> probe -> (completes: released by owner) or (times out: claim marked
/// abandoned; a continuation releases it the moment the stuck I/O finally completes — device replug
/// usually errors the stale handle — and the finder's retry window bounds the worst case by letting
/// ONE fresh attempt replace a still-stuck claim per window, so a recovered port re-appears without
/// a process restart at a bounded leak rate).
/// </para>
/// <para>
/// STATIC on purpose: a wedged COM port is machine-global state, not the state of one finder.
/// </para>
/// </remarks>
internal static class SerialPortProbeClaims
{
    private static readonly ConcurrentDictionary<string, Claim> Claims = new(
        EqualityComparer<string>.Create(
            static (a, b) => string.Equals(KeyOf(a!), KeyOf(b!), StringComparison.OrdinalIgnoreCase),
            static name => StringComparer.OrdinalIgnoreCase.GetHashCode(KeyOf(name))));

    /// <summary>
    /// One name for one port: a connect can spell it differently than the probe that holds it.
    /// Windows COM names ignore case, and macOS lists each port as both <c>/dev/cu.X</c> and
    /// <c>/dev/tty.X</c>.
    /// </summary>
    private static string KeyOf(string portName)
    {
        const string dialInPrefix = "/dev/tty.";
        return portName.StartsWith(dialInPrefix, StringComparison.Ordinal)
            ? "/dev/cu." + portName[dialInPrefix.Length..]
            : portName;
    }

    /// <summary>One probe's hold on one port.</summary>
    internal sealed class Claim
    {
        /// <summary>Set right after Task.Run; null means claimed-but-starting.</summary>
        public volatile Task? Probe;

        // -1 = in flight; >= 0 = abandoned at this Environment.TickCount64.
        private long _abandonedAtTicks = -1;
        public long AbandonedAtTicks
        {
            get => Interlocked.Read(ref _abandonedAtTicks);
            set => Interlocked.Exchange(ref _abandonedAtTicks, value);
        }

        /// <summary>Completes once the claim is released: no probe of it has the port open.</summary>
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>The claim that holds the port: <paramref name="claim"/> itself when the port was free.</summary>
    internal static Claim GetOrAdd(string portName, Claim claim) => Claims.GetOrAdd(portName, claim);

    /// <summary>Takes the port over from <paramref name="existing"/>, if that claim still holds it.</summary>
    internal static bool TryReplace(string portName, Claim existing, Claim claim) =>
        Claims.TryUpdate(portName, claim, existing);

    /// <summary>Ends <paramref name="claim"/>. A newer claim on the same port stays.</summary>
    internal static void Release(string portName, Claim claim)
    {
        // Atomic remove-only-if-same-claim: a TTL retry may have replaced the
        // entry with a newer claim that must survive this release.
        Claims.TryRemove(new KeyValuePair<string, Claim>(portName, claim));

        // After the removal, so whoever wakes up on it does not find the same claim again.
        claim.Released.TrySetResult();
    }

    /// <summary>
    /// Waits until no probe in this process, of any finder, holds <paramref name="portName"/>, or
    /// until <paramref name="limit"/> has passed. Returns at once when there is no probe.
    /// </summary>
    /// <remarks>
    /// Never throws for a probe that does not end: the caller then opens the port, and the platform
    /// decides. The time since a probe was abandoned counts towards the limit, so a wedged port
    /// delays the connects right after the scan and not every later one (issue #294).
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    internal static async Task WaitForProbeToEndAsync(
        string portName, TimeSpan limit, TimeProvider clock, CancellationToken cancellationToken)
    {
        var startedAt = clock.GetTimestamp();
        var startedAtTicks = Environment.TickCount64;

        // Again after each wait: another pass can have claimed the port in the meantime.
        while (Claims.TryGetValue(portName, out var claim))
        {
            var abandonedAt = claim.AbandonedAtTicks;
            var abandonedFor = abandonedAt >= 0 ? Math.Max(0, startedAtTicks - abandonedAt) : 0;
            var remaining = limit - clock.GetElapsedTime(startedAt) - TimeSpan.FromMilliseconds(abandonedFor);
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            try
            {
                await claim.Released.Task.WaitAsync(remaining, clock, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return;
            }
        }
    }

    /// <summary>Test seam: forgets every claim, so tests that simulate a hang do not affect each other.</summary>
    internal static void Clear() => Claims.Clear();
}
