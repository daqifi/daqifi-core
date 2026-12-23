using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Consumers;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;

namespace Daqifi.Core.Device.Discovery;

/// <summary>
/// Discovers DAQiFi devices connected via USB/Serial ports.
/// Probes each port with read-only SCPI queries and validates the replies.
/// </summary>
/// <remarks>
/// <para>
/// Port probes are claimed process-wide so a wedged USB CDC device can block at
/// most one thread per port (see issues #294 / #295). A pass that ends by timeout
/// or cancellation abandons its in-flight probe and leaves the claim behind while
/// that probe unwinds — bench-measured at ~57ms on a real Nq1 (was ~490ms before
/// the probe teardown was fixed in #486).
/// </para>
/// <para>
/// A pass that starts inside that drain window waits (bounded by both the window
/// and the caller's own timeout / token) for the claim to clear before probing, so
/// a prompt retry after a timed-out pass finds the device instead of silently
/// reporting none. Callers therefore do not need to hand-roll a backoff, but they
/// should still allow a realistic timeout: a retry given less budget than the drain
/// needs will report nothing, exactly as it would have before.
/// </para>
/// <para>
/// For the same reason a pass that was cancelled or timed out can return while a probe still has its
/// port open. <see cref="SerialStreamTransport.ConnectAsync"/> waits for that probe. A program that
/// opens the port without this library has to allow for it (issue #1219).
/// </para>
/// </remarks>
public class SerialDeviceFinder : DeviceFinderBase, IBusyPortReporter
{
    #region Constants

    private const int DefaultBaudRate = 9600;
    private const int ProbeWriteTimeoutMs = 1000;

    /// <summary>
    /// How long one read of the probe port waits for data, in milliseconds.
    /// </summary>
    /// <remarks>
    /// A probe that got no answer ends only after a read has found the port empty and the reader
    /// has come back from the next one, so a silent port costs two to three of these on top of
    /// <see cref="ResponseTimeoutMs"/> (issue #1287). At a full second a silent port could take
    /// twice as long as its answers were waited for. Not shorter, because every read that finds
    /// nothing ends in a thrown <see cref="TimeoutException"/>: twenty of them a second were
    /// bench-measured at ~180ms of CPU per 2s of probing.
    /// </remarks>
    private const int ProbeReadTimeoutMs = 100;

    /// <summary>
    /// Read timeout applied to the probe stream the moment the device has identified itself, in
    /// milliseconds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Pure stop latency, and only for the tail of a successful probe. The consumer's reader thread
    /// spends the probe parked in a blocking <see cref="Stream.Read(byte[], int, int)"/> and can
    /// only notice a stop request when that read returns, so the teardown join at the end of
    /// <see cref="RequestDeviceStatusAsync"/> is bounded by whatever timeout the in-flight read was
    /// issued with (#486).
    /// </para>
    /// <para>
    /// Applied from inside the status dispatch, which runs on the reader thread between two reads:
    /// the next read — the one teardown has to wait out — picks it up, and no read is in flight to
    /// be disturbed. Deliberately <em>not</em> applied for the whole probe, for the reason
    /// <see cref="ProbeReadTimeoutMs"/> gives.
    /// </para>
    /// </remarks>
    private const int PostIdentifyReadTimeoutMs = 50;

    /// <summary>
    /// How long the probe's teardown waits for the consumer's reader thread to exit, in milliseconds.
    /// </summary>
    /// <remarks>
    /// A probe that identified a device joins within <see cref="PostIdentifyReadTimeoutMs"/>; one
    /// that found nothing is still bounded by the read timeout it was running at. Left at the value
    /// the probe has always used.
    /// </remarks>
    private const int ConsumerStopTimeoutMs = 500;

    /// <summary>
    /// How long the probe's teardown waits for the producer's send queue to drain, in milliseconds.
    /// </summary>
    private const int ProducerStopTimeoutMs = 500;

    /// <summary>
    /// Pause between dropping DTR and closing the probe port, in milliseconds, so the device sees the
    /// de-assert before the handle goes away.
    /// </summary>
    private const int DtrSettleMs = 50;
    // Tightened for the GetDeviceInfo-only probe (closes #157):
    //   - 200ms wake instead of 1s — USB CDC enumerates fast
    //   - 1s response timeout instead of 4s — DAQiFi devices reply within
    //     a few hundred ms on USB
    //   - 300ms retry interval instead of 1s
    //   - 2 status attempts instead of 3 — combined with VID/PID prefilter we no
    //     longer need to be defensive against probing other vendors' ports
    private const int DeviceWakeUpDelayMs = 200;
    internal const int ResponseTimeoutMs = 1000;
    internal const int RetryIntervalMs = 300;
    private const int PollIntervalMs = 50;

    /// <summary>
    /// The longest a probe waits, over all its requests together, for them to be written to the
    /// port, in milliseconds.
    /// </summary>
    /// <remarks>
    /// Bounds a port that takes no data. With the reply times and the last look it keeps the
    /// exchange within 2.2s, so that a probe on a stalled computer still ends by itself before
    /// <see cref="DefaultPortProbeHardTimeoutMs"/>.
    /// </remarks>
    private const int WriteWaitLimitMs = 700;

    // A write normally ends at once. Just under the 15.6ms timer tick of Windows, on which 16ms
    // would take two ticks and stretch the limit above.
    private const int WritePollIntervalMs = 15;

    /// <summary>
    /// The longest a probe that got no answer goes on looking for one that has already arrived, in
    /// milliseconds. Only a computer that is late, or a board that keeps sending, takes all of it.
    /// </summary>
    private const int LastLookMs = 500;

    /// <summary>
    /// What a probe asks, one request per <see cref="RetryIntervalMs"/> until the board answers.
    /// </summary>
    /// <remarks>
    /// Firmware 3.10.0 refuses the status request while the board streams or records, so <c>*IDN?</c>
    /// goes last, for a board that left the status requests unanswered (issue #1232). It fits in the
    /// same response window: an idle board answers the first request and is never asked it, and a
    /// silent port takes no longer than before.
    /// </remarks>
    private static readonly IOutboundMessage<string>[] ProbeRequests =
    [
        ScpiMessageProducer.GetDeviceInfo,
        ScpiMessageProducer.GetDeviceInfo,
        ScpiMessageProducer.GetDeviceIdentity
    ];

    // Upper bound on concurrent SerialPort opens during a single discovery
    // pass. Most OS serial stacks tolerate 4-8 simultaneous opens cleanly;
    // beyond that, IO failures and slow opens stack up. Common case (with
    // VID/PID classifier) leaves 0-1 candidates so this cap rarely engages.
    //
    // Internal so the slot-contention test can size its port list from the cap
    // instead of hard-coding it — a raised cap would otherwise leave that test
    // silently under-subscribed and no longer testing contention at all.
    internal const int MaxParallelProbes = 4;
    // Hard ceiling on a single port probe. A wedged USB CDC device can hang
    // SerialPort.Open() inside native GetCommState indefinitely — no exception,
    // no cancellation (Open is uncancellable blocking I/O) — observed live on a
    // hung-firmware Nq1 (#294). The healthy probe's timed portion is ~1.2s
    // (DeviceWakeUpDelayMs 200 + ResponseTimeoutMs 1000) plus Open() itself;
    // DefaultPortProbeHardTimeoutMs (3s) is more than twice that, leaving room
    // for a slow open (fresh enumeration, parallel opens) while abandoning a
    // genuinely stuck port fast enough that discovery feels responsive (bench QA
    // feedback 2026-07-13: an 8s ceiling felt sluggish next to the 2-3s sweep
    // cadence). The same pair is what DiscoverAsync cites as ~1.2s per port.
    private const int DefaultPortProbeHardTimeoutMs = 3000;

    #endregion

    #region Private Fields

    private readonly int _baudRate;
    private readonly IUsbPortDescriptorProvider _usbPortDescriptorProvider;
    private readonly IUsbLocationProvider _usbLocationProvider;
    private readonly Func<string[]>? _portNameProvider;
    private readonly Func<string, CancellationToken, Task<IDeviceInfo?>>? _probeOverride;
    private readonly ISerialPortHolderProvider _portHolderProvider;
    private readonly Func<string, bool?> _portAccessProbe;
    // Process-wide per-port probe claims. A port is CLAIMED (atomically, via
    // GetOrAdd) before its probe starts and released when the probe completes,
    // so at most one probe can ever be in flight or abandoned per port across
    // ALL finder instances — the desktop apps sweep every 2-3s and the MCP
    // DaqifiAgent constructs a fresh finder per call, so without this a port
    // whose SerialPort.Open() wedges in uncancellable native I/O would leak one
    // blocked thread-pool thread per sweep/call (Qodo PR #295 review #1;
    // step-3.5 audit x2: per-instance state lost the bound for per-call finders,
    // and a non-atomic check-then-act lost it for concurrent instances).
    //
    // Lifecycle: claim -> probe -> (completes: released by owner) or (times out:
    // claim marked abandoned; a continuation releases it the moment the stuck
    // I/O finally completes — device replug usually errors the stale handle —
    // and QuarantineRetryTtlMs bounds the worst case by letting ONE fresh
    // attempt replace a still-stuck claim per TTL window, so a recovered port
    // re-appears without a process restart at a bounded leak rate).
    //
    // A claim abandoned by a timed-out / cancelled pass is usually NOT wedged; it
    // drains in ~57ms. Within AbandonedClaimDrainWaitMs a fresh pass waits for it
    // rather than reporting the port absent — see ProbeSafelyAsync.
    //
    // STATIC on purpose: a wedged COM port is machine-global state, not finder
    // state.
    private static readonly ConcurrentDictionary<string, PortProbeClaim> PortClaims = new(
        EqualityComparer<string>.Create(
            static (a, b) => string.Equals(ClaimKey(a!), ClaimKey(b!), StringComparison.OrdinalIgnoreCase),
            static name => StringComparer.OrdinalIgnoreCase.GetHashCode(ClaimKey(name))));

    /// <summary>
    /// One name for one port: a connect can spell it differently than the probe that holds it.
    /// Windows COM names ignore case, and macOS lists each port as both <c>/dev/cu.X</c> and
    /// <c>/dev/tty.X</c>.
    /// </summary>
    private static string ClaimKey(string portName)
    {
        const string dialInPrefix = "/dev/tty.";
        return portName.StartsWith(dialInPrefix, StringComparison.Ordinal)
            ? "/dev/cu." + portName[dialInPrefix.Length..]
            : portName;
    }

    private sealed class PortProbeClaim
    {
        /// <summary>Set right after Task.Run; null means claimed-but-starting.</summary>
        public volatile Task<IDeviceInfo?>? Probe;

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

    private static void ReleaseClaimIfOwned(string portName, PortProbeClaim claim)
    {
        // Atomic remove-only-if-same-claim: a TTL retry may have replaced the
        // entry with a newer claim that must survive this release.
        ((ICollection<KeyValuePair<string, PortProbeClaim>>)PortClaims)
            .Remove(new KeyValuePair<string, PortProbeClaim>(portName, claim));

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
        while (PortClaims.TryGetValue(portName, out var claim))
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

    // One fresh probe per wedged port per this window (monotonic ms).
    private const int DefaultQuarantineRetryTtlMs = 30_000;

    // Internal so tests can exercise the TTL retry without waiting 30s.
    internal static int QuarantineRetryTtlMs { get; set; } = DefaultQuarantineRetryTtlMs;

    // How long AFTER abandonment a claim is still treated as "probably draining"
    // rather than "wedged". A pass that ends by timeout or caller cancellation
    // abandons its in-flight probe, but that probe is usually NOT wedged — it is
    // unwinding the probe's cleanup (consumer/producer StopSafely, DTR drop + 50ms
    // settle, port close). Bench-measured on a real Nq1 (fw 3.7.2, USB, macOS): the
    // claim is held 58/57/55ms across three runs, then auto-released by the
    // abandonment continuation. It was 488/490/491ms before #486, when the consumer
    // stop self-joined the reader thread and burned its whole 500ms budget. Both
    // figures are for a port whose device answered before the pass was abandoned; a
    // port that never answers unwinds at its own read timeout instead, as it always
    // has (see PostIdentifyReadTimeoutMs).
    //
    // Within this window a fresh pass WAITS for the claim to clear instead of
    // skipping the port; past it, the port is presumed genuinely wedged and skipped
    // immediately as before. 1s is now ~17x the measured drain rather than ~2x —
    // deliberately left alone, because it is a ceiling on how long a fresh pass may
    // wait, not a cost anything pays: the wait ends the moment the claim clears, so
    // the extra headroom is free for healthy ports and still bounds a truly wedged
    // one at a single sub-second wait before it ages out of the window entirely.
    private const int DefaultAbandonedClaimDrainWaitMs = 1000;

    // Internal so tests can shrink the drain wait instead of burning ~1s per case.
    internal int AbandonedClaimDrainWaitMs { get; set; } = DefaultAbandonedClaimDrainWaitMs;

    /// <summary>
    /// Test seam: clears the process-wide port quarantine so hang-simulation
    /// tests can't contaminate each other through the shared dictionary.
    /// </summary>
    internal static void ResetPortQuarantineForTests()
    {
        PortClaims.Clear();
        QuarantineRetryTtlMs = DefaultQuarantineRetryTtlMs;
    }

    // Internal so tests can shrink the hard timeout instead of waiting out
    // DefaultPortProbeHardTimeoutMs (3s) per case.
    internal int PortProbeHardTimeoutMs { get; set; } = DefaultPortProbeHardTimeoutMs;

    #endregion

    #region Constructor

    /// <summary>
    /// Initializes a new instance of the SerialDeviceFinder class with default baud rate.
    /// </summary>
    public SerialDeviceFinder() : this(DefaultBaudRate)
    {
    }

    /// <summary>
    /// Initializes a new instance of the SerialDeviceFinder class.
    /// </summary>
    /// <param name="baudRate">The baud rate to use for serial connections.</param>
    public SerialDeviceFinder(int baudRate)
        : this(
            baudRate,
            usbPortDescriptorProvider: null,
            portHolderProvider: SerialPortHolderProviderFactory.CreateForCurrentPlatform())
    {
    }

    /// <summary>
    /// Initializes a new instance of the SerialDeviceFinder class with an
    /// explicit USB descriptor provider — primarily for tests that mock the
    /// platform-specific WMI / sysfs / ioreg lookup.
    /// </summary>
    /// <param name="baudRate">The baud rate to use for serial connections.</param>
    /// <param name="usbPortDescriptorProvider">
    /// Provider used to resolve a port's USB Vendor / Product ID before
    /// opening it. When null, a platform-default provider is used (Windows
    /// → WMI, Linux → sysfs, macOS → <c>ioreg</c>, others → no-op fallback;
    /// see <see cref="UsbPortDescriptorProviderFactory"/>). Pass
    /// <see cref="NullUsbPortDescriptorProvider.Instance"/> explicitly to
    /// force the legacy probe-everything behavior.
    /// </param>
    /// <param name="portNameProvider">
    /// Test seam: when non-null, supplies the candidate port-name list in
    /// place of <see cref="SerialStreamTransport.GetAvailablePortNames"/>.
    /// Lets unit tests deterministically exercise the descriptor / probe
    /// path on hosts (CI containers) that have no real serial ports.
    /// </param>
    /// <param name="usbLocationProvider">
    /// Provider used to resolve a discovered device's USB physical-location
    /// key. When null, a platform-default provider is used (Windows → WMI,
    /// others → no-op fallback).
    /// </param>
    /// <param name="probeOverride">
    /// Test seam: when non-null, replaces <see cref="TryGetDeviceInfoAsync"/>
    /// as the per-port probe. Lets unit tests simulate hung, slow, failing,
    /// or succeeding ports without real serial hardware (#294).
    /// </param>
    /// <param name="portHolderProvider">
    /// Finds the processes that have a port open, so a port another program uses is reported busy
    /// and never opened (issue #1098). When null, no holder check runs: the public constructors
    /// pass the platform provider, and tests that do not exercise the check stay free of an
    /// <c>lsof</c> run per probe.
    /// </param>
    /// <param name="portAccessProbe">
    /// Test seam: answers whether the current user may open a port that refused to open
    /// (<see langword="true"/>, <see langword="false"/>, or <see langword="null"/> for unknown), so a
    /// permission failure is reported as <see cref="BusySerialPortReason.AccessDenied"/> rather than
    /// as a port in use (issue #1210). When null, <see cref="SerialPortAccess.CurrentUserMayOpen"/>
    /// asks the OS.
    /// </param>
    internal SerialDeviceFinder(
        int baudRate,
        IUsbPortDescriptorProvider? usbPortDescriptorProvider,
        Func<string[]>? portNameProvider = null,
        IUsbLocationProvider? usbLocationProvider = null,
        Func<string, CancellationToken, Task<IDeviceInfo?>>? probeOverride = null,
        ISerialPortHolderProvider? portHolderProvider = null,
        Func<string, bool?>? portAccessProbe = null)
    {
        _baudRate = baudRate;
        _usbPortDescriptorProvider = usbPortDescriptorProvider
            ?? UsbPortDescriptorProviderFactory.CreateForCurrentPlatform();
        _portNameProvider = portNameProvider;
        _usbLocationProvider = usbLocationProvider
            ?? UsbLocationProviderFactory.CreateForCurrentPlatform();
        _probeOverride = probeOverride;
        _portHolderProvider = portHolderProvider ?? NullSerialPortHolderProvider.Instance;
        _portAccessProbe = portAccessProbe ?? SerialPortAccess.CurrentUserMayOpen;
    }

    #endregion

    #region Public Methods

    /// <summary>
    /// Ports that were present but already open during the most recent pass. Probes run
    /// concurrently and can finish out of order, so the pass bookkeeping lives in its own type.
    /// </summary>
    private readonly BusyPortLedger _busyPorts = new();

    /// <inheritdoc />
    IReadOnlyCollection<BusyPort> IBusyPortReporter.TakeBusyPortsFromLastPass()
        => _busyPorts.TakePortsFromLastPass();

    /// <summary>
    /// Probes each candidate serial port to identify DAQiFi devices.
    /// </summary>
    /// <inheritdoc />
    protected override async Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken passToken)
    {
        // Describes this pass alone; a port freed since the last one must not stay "busy".
        _busyPorts.BeginPass();

        var discoveredDevices = new List<IDeviceInfo>();
        // Pre-filter by USB VID/PID where the platform supports it
        // (closes #157). This drops discovery time from ~1 minute on a
        // typical Windows system (10+ COM ports each timing out at ~5s)
        // to <1s by skipping every non-DAQiFi port without opening it.
        // It also stops the previous behavior of sending SCPI commands
        // to other vendors' COM ports (Bluetooth radios, GPS, etc.).
        // Ports the descriptor provider can't classify fall through to
        // legacy probing, matched only by name-pattern in FilterProbableDaqifiPorts.
        var allPorts = _portNameProvider?.Invoke()
            ?? SerialStreamTransport.GetAvailablePortNames();
        var nameFilteredPorts = FilterProbableDaqifiPorts(allPorts);
        var availablePorts = FilterByUsbDescriptor(nameFilteredPorts).ToList();

        // Probe candidate ports in parallel (issue #157). Each SerialPort
        // is its own physical resource so concurrent opens are safe; the
        // VID/PID pre-filter typically leaves only 0-1 candidates anyway,
        // but the legacy fallback (null descriptor) can still surface
        // multiple unclassifiable ports — probing them sequentially adds
        // ~1.2s per port (DeviceWakeUpDelayMs + ResponseTimeoutMs).
        //
        // Cap concurrency at MaxParallelProbes so a 20-port system with
        // a missing descriptor provider doesn't open 20 serial handles at
        // once — most platforms throttle quietly above ~8 concurrent opens.
        //
        // The gate is taken INSIDE ProbeSafelyAsync, around the port open only.
        // Holding it across the whole call would let the abandoned-claim drain
        // wait — which opens nothing and merely awaits an already-running task —
        // occupy a slot, so a pass whose predecessor timed out with every slot
        // busy could park all MaxParallelProbes slots on drain waits and delay a
        // healthy port behind them (Qodo #454 pass 1 #2).
        var maxConcurrency = Math.Max(1, Math.Min(MaxParallelProbes, availablePorts.Count));
        using var probeGate = new SemaphoreSlim(maxConcurrency, maxConcurrency);

        var probeTasks = availablePorts.Select(async portName =>
        {
            var deviceInfo = await ProbeSafelyAsync(portName, probeGate, passToken).ConfigureAwait(false);
            if (deviceInfo != null)
            {
                // Raise per-probe rather than after Task.WhenAll: one hung port
                // must not silence every healthy device on the system (#294).
                // Fires on a worker thread, possibly concurrently with other
                // probes' events — handlers own their thread marshaling (both
                // desktop apps already dispatch to their UI thread).
                OnDeviceDiscovered(deviceInfo);
            }
            return deviceInfo;
        }).ToList();

        // Catch OCE here so a pass that ran out of time still answers with the probes that
        // finished. ProbeSafelyAsync rethrows OCE when the pass token fires so WhenAll
        // short-circuits the rest of the set.
        IDeviceInfo?[]? probeResults = null;
        try
        {
            probeResults = await Task.WhenAll(probeTasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (passToken.IsCancellationRequested)
        {
            // Drain any tasks that did finish successfully before the token fired.
            probeResults = probeTasks
                .Where(t => t.Status == TaskStatus.RanToCompletion)
                .Select(t => t.Result)
                .ToArray();

            // The list below is now the probes that finished, not the ports that exist. A
            // caller that reads absence from it as "the device went away" would drop every
            // device on a port this pass never reached, so say plainly that it is partial
            // (IPartialResultReporter). Set only here: this is the one path on which the
            // pass stops before working through everything it enumerated.
            MarkPassPartial();
        }

        // Events already fired per-probe above; this loop only aggregates the
        // return value.
        foreach (var deviceInfo in probeResults)
        {
            if (deviceInfo != null)
            {
                discoveredDevices.Add(deviceInfo);
            }
        }

        return discoveredDevices;
    }

    #endregion

    #region Private Methods

    /// <summary>
    /// Whether the OS still enumerates <paramref name="portName"/> right now.
    /// </summary>
    /// <remarks>
    /// Used only to tell "present but locked" from "gone", which the platform exception cannot.
    /// A provider that throws is treated as "still present": the busy report is an optimisation
    /// over counting a miss, and losing it should not be worse than not having it.
    /// </remarks>
    private bool IsPortStillPresent(string portName)
    {
        try
        {
            var ports = _portNameProvider?.Invoke()
                ?? SerialStreamTransport.GetAvailablePortNames();

            foreach (var p in ports)
            {
                if (string.Equals(p, portName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
        catch
        {
            // Fail CLOSED. This method exists to stop an absent port being rescued, so answering
            // "present" when we could not tell re-opens the exact hole it was added to close --
            // and feeds it into the location-confirmed path, which is deliberately unbounded. A
            // wrong "gone" costs one miss and MissThreshold absorbs it; a wrong "present" can keep
            // a phantom alive forever. It also matches the behaviour before any of this existed.
            return false;
        }
    }

    /// <summary>
    /// Attempts to probe a serial port and retrieve device information.
    /// Opens the port, sends GetDeviceInfo command, and waits for a status response.
    /// </summary>
    /// <param name="portName">The serial port name.</param>
    /// <param name="probeGate">
    /// Caps concurrent port opens for the sweep. Held only around the probe itself,
    /// never around claim acquisition or the abandoned-claim drain wait — neither
    /// opens a port, and holding a slot through them would throttle healthy ports
    /// behind ports that are merely draining.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Device info if a DAQiFi device responds, null otherwise — including
    /// when the port is claimed by a probe that is still genuinely in flight.
    /// Swallows non-cancellation exceptions so a single failing port doesn't tear
    /// down the whole concurrent probe pass; cancellation propagates so Task.WhenAll
    /// short-circuits when the caller's token is canceled.</returns>
    private async Task<IDeviceInfo?> ProbeSafelyAsync(
        string portName, SemaphoreSlim probeGate, CancellationToken cancellationToken)
    {
        PortProbeClaim? claim = null;
        var claimHandedToContinuation = false;
        try
        {
            // Claim the port BEFORE probing (atomic): at most one probe may be in
            // flight or abandoned per port process-wide, so one wedged port costs at
            // most ONE blocked thread per TTL window regardless of how many finder
            // instances sweep concurrently.
            claim = new PortProbeClaim();
            var claimed = false;
            var drainWaited = false;
            // Up to three attempts. Attempt 2 handles exactly one stale-completed
            // claim (its release continuation raced us) by clearing it and
            // re-claiming immediately, so an available port isn't skipped for a
            // whole sweep — that miss is invisible to the 2-3s desktop sweeps but
            // real for one-shot MCP discovery calls (Qodo pass 5 #3). Attempt 3
            // covers the drain wait below, whose worst path is
            // wait -> observe completed claim -> clear -> claim.
            for (var attempt = 0; attempt < 3 && !claimed; attempt++)
            {
                var existing = PortClaims.GetOrAdd(portName, claim);
                if (ReferenceEquals(existing, claim))
                {
                    claimed = true;
                    break;
                }

                if (existing.Probe is { IsCompleted: true })
                {
                    // Stale completed claim — clear it and retry the claim once.
                    ReleaseClaimIfOwned(portName, existing);
                    continue;
                }

                var abandonedAt = existing.AbandonedAtTicks;
                if (abandonedAt >= 0)
                {
                    var abandonedForMs = Environment.TickCount64 - abandonedAt;
                    if (abandonedForMs >= QuarantineRetryTtlMs
                        && PortClaims.TryUpdate(portName, claim, existing))
                    {
                        // TTL elapsed on a still-stuck claim — we won the retry.
                        claimed = true;
                        break;
                    }

                    // Freshly abandoned: the PREVIOUS pass ended by timeout or
                    // caller cancellation and left this claim behind while its
                    // probe unwinds — measured ~57ms, not wedged. The
                    // skip below costs ~1ms, so a caller that retries promptly
                    // (the MCP DaqifiAgent builds a fresh finder per call) would
                    // burn every retry inside the drain window and conclude no
                    // device exists. Wait for the claim to clear instead, bounded
                    // by both the drain window and the caller's own budget.
                    //
                    // This starts NO new probe and blocks NO new thread — we await
                    // the EXISTING probe task — so the one-blocked-thread-per-port
                    // bound from #294/#295 is untouched. A genuinely wedged port
                    // just burns the remaining window once and then ages out of it.
                    var pending = existing.Probe;
                    // Long arithmetic on purpose: abandonedForMs is unbounded (a
                    // claim whose TTL retry lost the race can be arbitrarily old),
                    // so narrowing it first could overflow into a large positive
                    // budget. Computed this way the result is always
                    // <= AbandonedClaimDrainWaitMs, making the cast below safe.
                    var drainBudgetMs = AbandonedClaimDrainWaitMs - abandonedForMs;
                    if (!drainWaited && pending != null && drainBudgetMs > 0
                        && !cancellationToken.IsCancellationRequested)
                    {
                        drainWaited = true;
                        using (var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                        {
                            drainCts.CancelAfter((int)drainBudgetMs);
                            try
                            {
                                await pending.WaitAsync(drainCts.Token).ConfigureAwait(false);
                            }
                            catch
                            {
                                // Drain window elapsed, caller cancelled, or the
                                // abandoned probe faulted. Its own continuation
                                // already observed any fault; all we needed was the
                                // "no longer in flight" edge. Re-check below.
                            }
                        }

                        // Surface caller cancellation rather than reporting the port
                        // as absent (mirrors the hard-timeout path below).
                        cancellationToken.ThrowIfCancellationRequested();
                        continue;
                    }
                }

                // In flight elsewhere, still wedged past the drain window but inside
                // the TTL, or another instance won the race — the port is spoken for.
                return null;
            }
            if (!claimed)
            {
                return null;
            }

            var probe = _probeOverride ?? TryGetDeviceInfoAsync;

            // Take a probe slot only now. Claim acquisition and the drain wait above
            // open no port, so gating them would just throttle healthy ports behind
            // ports that are draining. Released the moment this probe settles or is
            // abandoned — an abandoned probe holds no slot on later sweeps either.
            await probeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Task.Run: SerialPort.Open() (and DiscardInBuffer etc.) are synchronous
                // blocking I/O that would otherwise run on the CALLING thread up to the
                // probe's first await — in the desktop apps that thread is the UI thread,
                // and a slow or stuck open froze the whole window (#294). Pass
                // CancellationToken.None to Task.Run itself: the inner token still
                // cancels the probe's delays; we never want "cancelled before start"
                // to look like a probe fault.
                //
                // The holder check runs inside the same Task.Run, for the same reason: lsof takes
                // 0.1-0.25 s, and that must not run on the caller's thread either. It also sits
                // under the hard per-port timeout below.
                var probeClaim = claim;
                var probeTask = Task.Run(
                    () => ProbeUnlessHeldAsync(portName, probe, probeClaim, cancellationToken),
                    CancellationToken.None);
                claim.Probe = probeTask;

                // Hard per-port ceiling: a wedged CDC device hangs Open() inside native
                // GetCommState with no exception, so the catch below never fires and,
                // pre-#294, Task.WhenAll in DiscoverAsync never settled. Open() is
                // uncancellable, so on timeout the stuck task is ABANDONED — its own
                // finally block closes the port if the kernel ever completes the I/O.
                var winner = await Task.WhenAny(
                    probeTask,
                    Task.Delay(PortProbeHardTimeoutMs, cancellationToken)).ConfigureAwait(false);

                if (winner != probeTask)
                {
                    if (probeTask.IsCompletedSuccessfully)
                    {
                        // The probe finished right at the timeout/cancellation boundary —
                        // honor DiscoverAsync's "settle for whatever probes already
                        // finished cleanly" contract instead of discarding a completed
                        // result (Qodo pass 5 #4). The finally releases our claim.
                        return await probeTask.ConfigureAwait(false);
                    }

                    // Whether the wait ended by timeout or by caller cancellation, the
                    // uncancellable probe may still be blocked in native I/O — mark the
                    // claim abandoned BEFORE surfacing cancellation, so a cancelled sweep
                    // can't walk away from an untracked probe (Qodo PR #295 pass 2 #1).
                    claim.AbandonedAtTicks = Environment.TickCount64;
                    claimHandedToContinuation = true;

                    // When the abandoned I/O finally completes (any way), observe its
                    // fault so it can't surface as an UnobservedTaskException, and release
                    // the claim — atomically only if it's still ours (a TTL retry may have
                    // replaced it with a newer attempt that must survive).
                    var abandonedClaim = claim;
                    _ = probeTask.ContinueWith(
                        t =>
                        {
                            _ = t.Exception;
                            ReleaseClaimIfOwned(portName, abandonedClaim);
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);

                    // Surface caller cancellation only after tracking the abandoned probe.
                    cancellationToken.ThrowIfCancellationRequested();
                    return null;
                }

                return await probeTask.ConfigureAwait(false);
            }
            finally
            {
                probeGate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Caller asked to stop — propagate so Task.WhenAll observes the
            // cancellation and short-circuits the rest of the probe set.
            throw;
        }
        catch
        {
            // Probe failure (port locked, no response, IO error, etc.) is
            // expected for non-DAQiFi serial devices — keep the rest of the
            // concurrent probe set going and return no device for this port.
            return null;
        }
        finally
        {
            // Release our claim unless the abandonment continuation now owns it
            // (it releases when the stuck I/O eventually completes). Claims we
            // never won (ReferenceEquals miss) were never inserted under our
            // identity, so ReleaseClaimIfOwned is a no-op for them.
            if (claim != null && !claimHandedToContinuation)
            {
                ReleaseClaimIfOwned(portName, claim);
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="probe"/> on <paramref name="portName"/>, unless another process has
    /// the port open. Such a port is recorded as busy, with its holders, and is never opened.
    /// </summary>
    /// <remarks>
    /// On macOS and Linux the open does not fail when a program such as <c>cat</c> or
    /// <c>screen</c> holds the port without exclusive use, so the failed-open path in
    /// <see cref="TryGetDeviceInfoAsync"/> never ran. The probe then shared the port with that
    /// program: each got part of the reply, the device was found only some of the time, and the
    /// other program received the probe's DTR change and SCPI traffic every pass (issue #1098).
    /// </remarks>
    private Task<IDeviceInfo?> ProbeUnlessHeldAsync(
        string portName,
        Func<string, CancellationToken, Task<IDeviceInfo?>> probe,
        PortProbeClaim claim,
        CancellationToken cancellationToken)
    {
        // Captured before the lookup, as TryGetDeviceInfoAsync does, so a probe abandoned on the
        // hard timeout cannot record its answer against a later pass.
        var probePass = _busyPorts.CurrentPass;

        IReadOnlyList<SerialPortHolder>? holders;
        try
        {
            holders = _portHolderProvider.GetHolders(portName);
        }
        catch
        {
            // Unknown holders: probe as before this check existed.
            holders = null;
        }

        // The lookup takes no token and can run for up to a second (lsof, the /proc scan). A
        // caller who cancelled during it must not see the port opened and DTR raised afterwards:
        // the probe's first cancellable wait comes only after both.
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IDeviceInfo?>(cancellationToken);
        }

        // The same for a lookup that outlived the hard per-port timeout without the caller
        // cancelling: discovery has already returned without this port, and the caller may be
        // connecting to the device by now, so opening the port here would cut into that session.
        // The claim stays held until this worker exits; the abandonment continuation releases it.
        if (claim.AbandonedAtTicks >= 0)
        {
            return Task.FromResult<IDeviceInfo?>(null);
        }

        if (holders is { Count: > 0 })
        {
            // A process holds an open file on the port, so the port is present; the presence check
            // that the failed-open path needs does not apply here.
            _busyPorts.Record(probePass, new BusyPort(portName, TryGetLocationKey(portName), holders));
            return Task.FromResult<IDeviceInfo?>(null);
        }

        return probe(portName, cancellationToken);
    }

    /// <summary>
    /// Says why <paramref name="portName"/>, which is present, refused to open. A probe that
    /// throws counts as unknown, which keeps <see cref="BusySerialPortReason.InUse"/>: the busy
    /// report must not be lost to a misbehaving check.
    /// </summary>
    private BusySerialPortReason ClassifyRefusedOpen(string portName)
    {
        bool? mayOpen;
        try
        {
            mayOpen = _portAccessProbe(portName);
        }
        catch
        {
            mayOpen = null;
        }

        return SerialPortAccess.ClassifyRefusedOpen(mayOpen);
    }

    /// <summary>
    /// The USB physical-location key of <paramref name="portName"/>, or null when the provider has
    /// none or throws. Location is enrichment metadata: a misbehaving custom provider must never
    /// discard a device or a busy report.
    /// </summary>
    private string? TryGetLocationKey(string portName)
    {
        try
        {
            return _usbLocationProvider.GetLocationKey(portName);
        }
        catch
        {
            return null;
        }
    }

    /// <param name="portName">The serial port name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Device info if a DAQiFi device responds, null otherwise.</returns>
    private async Task<IDeviceInfo?> TryGetDeviceInfoAsync(string portName, CancellationToken cancellationToken)
    {
        // Captured at ENTRY, not at write time. A probe abandoned on the hard per-port timeout
        // keeps running and may reach its catch during a LATER pass; stamping it with the pass it
        // actually belongs to is what stops that late answer being consumed as a fresh observation.
        var probePass = _busyPorts.CurrentPass;

        SerialPort? port = null;

        try
        {
            port = new SerialPort(portName, _baudRate)
            {
                ReadTimeout = ProbeReadTimeoutMs,
                WriteTimeout = ProbeWriteTimeoutMs
            };

            port.Open();
            port.DtrEnable = true;

            // Wait for device to wake up (devices need time after DTR is enabled)
            await Task.Delay(DeviceWakeUpDelayMs, cancellationToken).ConfigureAwait(false);

            var statusMessage = await RequestDeviceStatusAsync(port.BaseStream, cancellationToken)
                .ConfigureAwait(false);

            if (statusMessage == null)
            {
                return null; // Not a DAQiFi device or device not responding
            }

            string? locationKey;
            try
            {
                locationKey = _usbLocationProvider.GetLocationKey(portName);
            }
            catch
            {
                // Location resolution is enrichment metadata, not identification — a
                // misbehaving custom IUsbLocationProvider must never discard an otherwise
                // successfully-probed device by throwing into the broad catch below.
                // Mirrors FilterByUsbDescriptor's handling of a throwing
                // IUsbPortDescriptorProvider.
                locationKey = null;
            }

            return BuildDeviceInfo(statusMessage, portName, locationKey);
        }
        catch (UnauthorizedAccessException)
        {
            // The port is there; something else already has it open — very often the caller's
            // own application, holding the device it is actively using. Recorded rather than
            // folded into the null below, because "busy" and "not a DAQiFi device" are the same
            // answer to this method and completely different answers to the caller (issue #532).
            //
            // Measured 2026-08-20: opening a COM port twice on Windows with
            // System.IO.Ports.SerialPort throws System.UnauthorizedAccessException ("Access to
            // the port 'COM12' is denied"), so a LOCKED port does raise this. That is all it
            // shows -- see the presence check below for why it is not sufficient on its own.
            // The USB physical location is resolved from the OS, not from the port, so it is
            // available precisely here — on the one path where the port cannot be opened. It is
            // what stops a reused port name from vouching for a device that has gone.
            string? busyLocationKey;
            try
            {
                busyLocationKey = _usbLocationProvider.GetLocationKey(portName);
            }
            catch
            {
                // Same contract as the success path: a misbehaving custom provider degrades the
                // match to port-name-only, it does not take out the busy report.
                busyLocationKey = null;
            }

            // "Access is denied" does NOT mean "the port is there". This repository already
            // documents the trap (SerialPortConnectException): on macOS and Linux a MISSING port
            // and a port held by another process produce byte-identical exceptions -- same type,
            // same message. My Windows measurement only ever showed that a LOCKED port throws
            // this; it never showed the converse, and generalising from it would have been wrong
            // on the very platform issue #532 was reproduced on.
            //
            // So presence is established the way SerialPortConnectException establishes it: by
            // asking the OS separately, not by reading the exception. A port unplugged between
            // enumeration and Open() is gone, not busy, and must not suppress a genuine miss.
            if (!IsPortStillPresent(portName))
            {
                return null;
            }

            // Present, but held or forbidden: the exception is the same for both on macOS and
            // Linux (issue #1210). A Linux user who is not in dialout must not be told to close a
            // program that does not exist, so the OS is asked about the permission separately.
            _busyPorts.Record(
                probePass,
                new BusyPort(portName, busyLocationKey, Reason: ClassifyRefusedOpen(portName)));
            return null;
        }
        catch (OperationCanceledException)
        {
            // Caller cancelled (e.g. during the wake / echo-disable delays). Propagate so the
            // DiscoverAsync Task.WhenAll cancellation path runs — don't convert it into a probe-miss.
            throw;
        }
        catch (Exception)
        {
            // Any other error - not a valid DAQiFi device or port unavailable
            return null;
        }
        finally
        {
            // Clean up resources. The producer and consumer are already gone by here —
            // RequestDeviceStatusAsync owns them and tears them down inside its own finally, so the
            // reader thread has provably exited before the port below is closed under it.
            try
            {
                if (port is { IsOpen: true })
                {
                    port.DtrEnable = false;
                    await Task.Delay(DtrSettleMs).ConfigureAwait(false); // Give DTR time to be processed
                    port.Close();
                }

                port?.Dispose();
            }
            catch
            {
                // Ignore cleanup errors
            }
        }
    }

    /// <summary>
    /// Asks an already-open device stream to identify itself and returns its status message, or
    /// <c>null</c> if nothing answered within <see cref="ResponseTimeoutMs"/>. For a board that
    /// refuses the status request because it is streaming or recording, the message carries only the
    /// part number and serial number from its <c>*IDN?</c> reply (issue #1232).
    /// </summary>
    /// <param name="stream">
    /// The open device stream. Owned by the caller: this method starts and stops its own producer
    /// and consumer over it, and both are fully torn down before it returns, but the stream itself
    /// is left open.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="timeProvider">What the time limits are measured by; the system clock when omitted.</param>
    /// <remarks>
    /// Split out of <see cref="TryGetDeviceInfoAsync"/> — which owns the port lifecycle — so the
    /// request/reply exchange and its teardown can be exercised against a scripted stream with no
    /// serial hardware attached (#486).
    /// </remarks>
    internal static async Task<DaqifiOutMessage?> RequestDeviceStatusAsync(
        Stream stream, CancellationToken cancellationToken, TimeProvider? timeProvider = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        MessageProducer<string>? producer = null;
        StreamMessageConsumer<DaqifiOutMessage>? consumer = null;
        // Noted before anything touches the stream so the shortened teardown timeout can be put back
        // — the stream belongs to the caller, and a probe has no business changing how it reads
        // afterwards.
        var originalReadTimeout = TryGetReadTimeout(stream);

        try
        {
            producer = new MessageProducer<string>(stream);
            producer.Start();

            var parser = new ProbeReplyParser();
            consumer = new StreamMessageConsumer<DaqifiOutMessage>(stream, parser);

            // Carries the status message itself rather than signalling a separately-assigned local:
            // the message is published on the consumer's reader thread and read back on whichever
            // thread resumes below, and handing it through the completion source is what makes that
            // hand-off ordered instead of a bare cross-thread field write.
            //
            // RunContinuationsAsynchronously is load-bearing, not a style choice (#486). This source
            // is completed from inside the consumer's MessageReceived dispatch, i.e. ON the reader
            // thread. With inline continuations the rest of this method — the poll-loop exit and the
            // whole finally block below — resumed on that same reader thread, and the first thing
            // the finally does is StopSafely, which joins it. The reader was then waiting for
            // itself: the join could never succeed, so it burned its full timeout on every
            // successful probe and left the consumer un-joined afterwards. Bench-measured on a real
            // Nq1: that single self-join was ~500ms of an ~830ms serial identify.
            var statusReceived =
                new TaskCompletionSource<DaqifiOutMessage>(TaskCreationOptions.RunContinuationsAsynchronously);

            // MessageParsed rather than MessageReceived: the probe never looks at the raw buffer,
            // and subscribing to the event that carries it would make the consumer snapshot the
            // buffer on every read for nothing (issue #490).
            consumer.MessageParsed += parsed =>
            {
                if (parsed.Data is DaqifiOutMessage message
                    && (parsed is IdentificationMessage
                        || ProtobufProtocolHandler.DetectMessageType(message) == ProtobufMessageType.Status))
                {
                    // We have what we came for, so shorten the reader's next read before releasing
                    // the waiter below — see PostIdentifyReadTimeoutMs. This runs on the reader
                    // thread, between two reads, which is the one moment the timeout can be changed
                    // without a read already in flight under the old value.
                    ShortenReadTimeoutForTeardown(stream);
                    statusReceived.TrySetResult(message);
                }
            };

            consumer.Start();

            // Identity probe: read-only queries only (see ProbeRequests). The rest of the old setup
            // sequence (StopStreaming / TurnDeviceOn / SetProtobufStreamFormat) is connection setup, not
            // identification — a healthy DAQiFi answers one of the queries regardless of stream format or
            // power state, so the caller setting up an actual connection still owns those. Echo is left
            // alone too: an echo-on device wraps its reply in the echoed command text plus a trailing
            // "DAQIFI>" prompt, but ProtobufMessageParser now resyncs past that non-protobuf noise to
            // the embedded frame (issue #268), so the probe stays query-only (closes #157)
            // instead of toggling device echo.
            //
            // Each request is given its own time, counted from when it has been written, and none is
            // skipped: against one deadline for all, a computer that stalled for a moment gave up
            // without having asked a busy board the question it answers (issue #1287).
            var waitedForWrites = 0;
            for (var i = 0; i < ProbeRequests.Length && !Done(); i++)
            {
                // Send only queues it for the producer's own thread.
                producer.Send(ProbeRequests[i]);
                while (!producer.IsIdle && waitedForWrites < WriteWaitLimitMs && !Done())
                {
                    await WaitForStatusAsync(WritePollIntervalMs).ConfigureAwait(false);
                    waitedForWrites += WritePollIntervalMs;
                }

                if (!producer.IsIdle)
                {
                    break; // The port does not take it, so there is nothing to wait for.
                }

                await WaitForStatusAsync(i < ProbeRequests.Length - 1
                    ? RetryIntervalMs
                    : ResponseTimeoutMs - i * RetryIntervalMs).ConfigureAwait(false);
            }

            // A last look at the port. The time can run out while a reply is already there and only
            // this computer is late to read it. Over as soon as a read finds the port empty.
            var readsStarted = consumer.ReadsStarted;
            for (var waited = 0;
                 waited < LastLookMs && !Done() && !consumer.HasFinishedEmptyReadStartedAfter(readsStarted);
                 waited += PollIntervalMs)
            {
                await WaitForStatusAsync(PollIntervalMs).ConfigureAwait(false);
            }

            return statusReceived.Task.IsCompletedSuccessfully ? statusReceived.Task.Result : null;

            bool Done() => statusReceived.Task.IsCompleted || cancellationToken.IsCancellationRequested;

            Task WaitForStatusAsync(int milliseconds) => Task.WhenAny(
                statusReceived.Task,
                Task.Delay(TimeSpan.FromMilliseconds(milliseconds), clock, cancellationToken));
        }
        finally
        {
            // Clean up resources
            try
            {
                consumer?.StopSafely(ConsumerStopTimeoutMs);
                consumer?.Dispose();
            }
            catch
            {
                // Ignore cleanup errors
            }

            // Strictly after the consumer has been joined: the short timeout is what makes that join
            // quick, so restoring any earlier would give the benefit back. By here the reader has
            // exited, so this is also the only thread touching the stream.
            RestoreReadTimeout(stream, originalReadTimeout);

            try
            {
                producer?.StopSafely(ProducerStopTimeoutMs);
                producer?.Dispose();
            }
            catch
            {
                // Ignore cleanup errors
            }
        }
    }

    /// <summary>
    /// Reads protobuf frames like <see cref="ProtobufMessageParser"/>, and also a <c>*IDN?</c> reply
    /// in the text between them.
    /// </summary>
    /// <remarks>
    /// The text is looked for in the bytes as they arrive, apart from the frames: a board that
    /// streams on this port sends the reply between its frames, and the frame parser discards text.
    /// </remarks>
    private sealed class ProbeReplyParser : IMessageParser<DaqifiOutMessage>
    {
        private readonly ProtobufMessageParser _frames = new();
        private readonly StringBuilder _latestText = new();

        // How many bytes the last call left unconsumed. The next call gets them again, first.
        private int _seenBytes;

        public IEnumerable<IInboundMessage<DaqifiOutMessage>> ParseMessages(byte[] data, out int consumedBytes)
            => ParseMessages(new ReadOnlySpan<byte>(data), out consumedBytes);

        public IEnumerable<IInboundMessage<DaqifiOutMessage>> ParseMessages(
            ReadOnlySpan<byte> data, out int consumedBytes)
        {
            _latestText.Append(Encoding.Latin1.GetString(data[_seenBytes..]));

            var messages = _frames.ParseMessages(data, out consumedBytes).ToList();
            _seenBytes = data.Length - consumedBytes;

            if (IdentificationReply.TryRead(_latestText.ToString()) is { } identity)
            {
                // After the frames, so a status in the same batch, which says more, is taken first.
                messages.Add(new IdentificationMessage(identity));
                _latestText.Clear();
            }
            else if (_latestText.Length > IdentificationReply.MaxLength)
            {
                _latestText.Remove(0, _latestText.Length - IdentificationReply.MaxLength);
            }

            return messages;
        }
    }

    /// <summary>
    /// A <c>*IDN?</c> reply. Its own type because the message has no channel counts, which is what
    /// a status is otherwise recognized by.
    /// </summary>
    private sealed class IdentificationMessage(DaqifiOutMessage identity) : ProtobufMessage(identity);

    /// <summary>
    /// Reads a stream's current read timeout, or <c>null</c> when it does not have one.
    /// </summary>
    private static int? TryGetReadTimeout(Stream stream)
    {
        try
        {
            return stream.CanTimeout ? stream.ReadTimeout : null;
        }
        catch
        {
            // A stream that claims CanTimeout but refuses the getter has nothing to restore either.
            return null;
        }
    }

    /// <summary>
    /// Puts back the read timeout the stream had before the probe shortened it.
    /// </summary>
    /// <remarks>
    /// Writes only when the value actually differs, so a probe that never shortened anything — a
    /// port that answered nothing, most commonly — leaves the stream completely untouched rather
    /// than rewriting it with its own value.
    /// </remarks>
    private static void RestoreReadTimeout(Stream stream, int? originalReadTimeout)
    {
        if (originalReadTimeout is not { } original)
        {
            return;
        }

        try
        {
            if (stream.CanTimeout && stream.ReadTimeout != original)
            {
                stream.ReadTimeout = original;
            }
        }
        catch
        {
            // Best-effort, exactly as the shortening was.
        }
    }

    /// <summary>
    /// Drops the probe stream's read timeout to <see cref="PostIdentifyReadTimeoutMs"/> so the
    /// reader notices the imminent stop promptly.
    /// </summary>
    /// <remarks>
    /// Best-effort by design. A stream that does not support timeouts, or refuses this one, simply
    /// keeps the timeout it had — the teardown is correct either way, just slower — and this runs
    /// inside a consumer callback, where an escaping exception would be reported as a message-
    /// handling failure and hide a perfectly good status message.
    /// </remarks>
    private static void ShortenReadTimeoutForTeardown(Stream stream)
    {
        try
        {
            if (!stream.CanTimeout)
            {
                return;
            }

            // Infinite reads as "smaller than any timeout" numerically (-1) and is the one case that
            // most needs shortening, so it is tested for rather than compared.
            var current = stream.ReadTimeout;
            if (current == Timeout.Infinite || current > PostIdentifyReadTimeoutMs)
            {
                stream.ReadTimeout = PostIdentifyReadTimeoutMs;
            }
        }
        catch
        {
            // Not supported on this stream — leave it as it is.
        }
    }

    /// <summary>
    /// Filters the post-name-filter ports down to those whose USB descriptor
    /// matches a known DAQiFi VID/PID. Ports the provider can't classify
    /// (returns null) fall through to probing — preserves cross-platform
    /// behavior where the provider doesn't have a real impl.
    /// </summary>
    private IEnumerable<string> FilterByUsbDescriptor(IEnumerable<string> ports)
    {
        foreach (var port in ports)
        {
            UsbPortDescriptor? descriptor;
            try
            {
                descriptor = _usbPortDescriptorProvider.GetDescriptor(port);
            }
            catch
            {
                // A misbehaving descriptor provider must never block discovery.
                // The shipped providers already swallow their own errors, but
                // a custom IUsbPortDescriptorProvider could throw — fall back
                // to legacy probing rather than aborting the whole scan.
                descriptor = null;
            }

            if (descriptor == null)
            {
                // No classification available — preserve legacy behavior
                // and probe the port (caller's name filter has already
                // removed the obvious non-candidates).
                yield return port;
                continue;
            }
            if (DaqifiUsbIds.IsDaqifiCdcDevice(descriptor))
            {
                yield return port;
            }
            // else: not a DAQiFi device — skip without opening / probing.
        }
    }

    /// <summary>
    /// Filters the list of available ports to only include those likely to be DAQiFi devices.
    /// Excludes debug ports, Bluetooth ports, and on macOS prefers /dev/cu.* over /dev/tty.*.
    /// </summary>
    /// <param name="allPorts">All available serial port names.</param>
    /// <returns>Filtered list of ports to probe.</returns>
    private static IEnumerable<string> FilterProbableDaqifiPorts(string[] allPorts)
    {
        // Skip debug and bluetooth ports which are unlikely to be DAQiFi devices
        var excludePatterns = new[]
        {
            "debug",
            "Bluetooth",
            "wlan"
        };

        var filteredPorts = allPorts
            .Where(port => !excludePatterns.Any(pattern =>
                port.Contains(pattern, StringComparison.OrdinalIgnoreCase)));

        // On macOS/Linux, prefer /dev/cu.* ports (for outgoing connections) over /dev/tty.* ports
        // If we have both cu and tty versions of the same port, only use cu
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ||
            RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            var cuPorts = filteredPorts.Where(p => p.StartsWith("/dev/cu.")).ToList();
            var ttyPorts = filteredPorts.Where(p => p.StartsWith("/dev/tty.")).ToList();

            // For each tty port, check if there's a corresponding cu port
            // If so, skip the tty port
            var portsToProbe = new List<string>(cuPorts);
            foreach (var ttyPort in ttyPorts)
            {
                var cuEquivalent = ttyPort.Replace("/dev/tty.", "/dev/cu.");
                if (!cuPorts.Contains(cuEquivalent))
                {
                    portsToProbe.Add(ttyPort);
                }
            }

            // Add any non-tty/cu ports (like /dev/ttyUSB0, /dev/ttyACM0)
            portsToProbe.AddRange(filteredPorts.Where(p =>
                !p.StartsWith("/dev/cu.") && !p.StartsWith("/dev/tty.")));

            return portsToProbe;
        }

        return filteredPorts;
    }

    /// <summary>
    /// Maps a device's status message to <see cref="DeviceInfo"/>. Pure mapping logic split out
    /// from <see cref="TryGetDeviceInfoAsync"/> (which owns the SerialPort probe and any
    /// IUsbLocationProvider error handling) so it can be unit tested directly with a
    /// hand-constructed <see cref="DaqifiOutMessage"/> — no real serial port required.
    /// </summary>
    /// <param name="statusMessage">
    /// The device's SYSInfo status response, or the part number and serial number alone for a board
    /// that was busy (see <see cref="RequestDeviceStatusAsync"/>); the rest is known after a connect.
    /// </param>
    /// <param name="portName">The serial port name the device was probed on.</param>
    /// <param name="locationKey">The already-resolved USB physical-location key, or null.</param>
    internal static DeviceInfo BuildDeviceInfo(DaqifiOutMessage statusMessage, string portName, string? locationKey)
    {
        return new DeviceInfo
        {
            Name = !string.IsNullOrWhiteSpace(statusMessage.DevicePn)
                ? statusMessage.DevicePn
                : portName,
            FriendlyName = DeviceInfo.Reported(statusMessage.FriendlyDeviceName),
            PartNumber = DeviceInfo.Reported(statusMessage.DevicePn),
            HostName = DeviceInfo.Reported(statusMessage.HostName),
            SerialNumber = statusMessage.DeviceSn.ToString(),
            FirmwareVersion = statusMessage.DeviceFwRev ?? "Unknown",
            ConnectionType = ConnectionType.Serial,
            PortName = portName,
            Type = DeviceTypeDetector.DetectFromPartNumber(statusMessage.DevicePn),
            IsPowerOn = true,
            LocationKey = locationKey
        };
    }

    #endregion
}
