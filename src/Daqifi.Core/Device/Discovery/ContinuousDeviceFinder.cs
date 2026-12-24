using Daqifi.Core.Device.Internal;
using Daqifi.Core.Internal;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.Discovery;

/// <summary>
/// Wraps an <see cref="IDeviceFinder"/> and turns its per-call discovery into a
/// continuous, stateful scan. The finder repeatedly runs discovery passes on a
/// configurable cadence, maintains a deduplicated live set of devices across
/// passes, and raises <see cref="DeviceDiscovered"/> when a device first appears,
/// <see cref="DeviceUpdated"/> when a device it already holds comes back with different
/// metadata, and <see cref="DeviceLost"/> when a device has been absent for
/// <see cref="ContinuousDiscoveryOptions.MissThreshold"/> consecutive passes. A UI
/// can bind directly to <see cref="Devices"/> plus these events instead of writing
/// its own polling loop and stale-removal logic.
/// </summary>
/// <remarks>
/// One instance wraps a single <see cref="IDeviceFinder"/>. For multi-transport
/// continuous discovery (WiFi, Serial, HID), wrap one
/// <see cref="AllTransportsDeviceFinder"/> rather than creating one
/// <see cref="ContinuousDeviceFinder"/> per transport — that composite already
/// fans out and deduplicates, as its remarks describe. The trade-off is that
/// every transport then shares one <see cref="ContinuousDiscoveryOptions"/>
/// (scan interval, pass timeout, miss threshold, identity selector, inner-finder
/// ownership), one start/stop lifecycle and one live set; use separate instances
/// when transports need any of those independently.
/// </remarks>
public sealed class ContinuousDeviceFinder : IAsyncDisposable, IDisposable
{
    #region Private Types

    /// <summary>
    /// Tracks a device in the live set along with how many consecutive passes it
    /// has been missing.
    /// </summary>
    private sealed class TrackedDevice
    {
        public TrackedDevice(IDeviceInfo info)
        {
            Info = info;
        }

        /// <summary>The most recent metadata observed for the device.</summary>
        public IDeviceInfo Info { get; set; }

        /// <summary>Consecutive passes in which the device was not seen.</summary>
        public int MissCount { get; set; }

        /// <summary>
        /// Consecutive passes rescued on a busy port whose USB location could NOT be checked,
        /// so the only evidence was a port name.
        /// </summary>
        public int WeakRescueCount { get; set; }
    }

    /// <summary>
    /// What one reconciliation changed. The scan loop adds the outcome of the pass and the
    /// cadence to make the <see cref="DiscoveryPassReport"/> a consumer sees, so the counting
    /// stays in <see cref="Reconcile"/>, where the live set is held under its lock.
    /// </summary>
    internal readonly record struct DiscoveryPassChanges(
        int DevicesSeen,
        int NewDevices,
        int MetadataUpdates,
        int LostDevices);

    /// <summary>
    /// Where the scan loop is in its life. <see cref="_lifecycle"/> is the one place this lives,
    /// and <see cref="TransitionTo"/> is the only thing that changes it.
    /// </summary>
    /// <remarks>
    /// <see cref="Stopping"/> is the state the old <c>_running</c> flag could not express: a stop
    /// has cancelled the loop but the loop has not exited yet, because its pass is still inside
    /// the wrapped finder. A flag that read "not running" from the moment the stop began let a
    /// <see cref="Start"/> in that window launch a second loop beside the first, let a second
    /// <see cref="StopAsync"/> return before the loop had stopped, and let <see cref="Dispose"/>
    /// dispose the wrapped finder under the pass it never waited for.
    /// </remarks>
    private enum ScanLifecycle
    {
        /// <summary>No loop exists.</summary>
        Idle,

        /// <summary>The loop is scanning, or is about to once the loop before it has exited.</summary>
        Running,

        /// <summary>A stop has cancelled the loop and the loop has not exited yet.</summary>
        Stopping,

        /// <summary>The finder has released its resources. Terminal.</summary>
        Disposed,
    }

    #endregion

    #region Private Fields

    private readonly IDeviceFinder _finder;
    private readonly TimeSpan _interval;
    private readonly TimeSpan _passTimeout;
    /// <summary>
    /// How many consecutive passes a device may be held by a busy port that could not be
    /// location-checked. Generous, because a name-only match is usually still the right answer;
    /// finite, because on that evidence alone it cannot be trusted forever.
    /// </summary>
    private const int MaxWeakBusyRescues = 20;

    private readonly int _missThreshold;
    private readonly Func<IDeviceInfo, string>? _identitySelector;
    private readonly bool _leaveInnerFinderOpen;
    private readonly IProgress<DiscoveryPassReport>? _progress;

    private readonly Dictionary<string, TrackedDevice> _devices = new(StringComparer.Ordinal);
    private readonly Lock _devicesLock = new();
    /// <summary>
    /// Guards <see cref="_lifecycle"/>, <see cref="_cts"/>, <see cref="_loopTask"/> and
    /// <see cref="_stopTask"/>. Only ever held for those assignments, never across a wait on the loop.
    /// </summary>
    private readonly Lock _lifecycleLock = new();

    private ScanLifecycle _lifecycle = ScanLifecycle.Idle;

    /// <summary>
    /// The running loop's token source: set only while <see cref="_lifecycle"/> is
    /// <see cref="ScanLifecycle.Running"/>. The stop that moves the loop to
    /// <see cref="ScanLifecycle.Stopping"/> takes it, and cancels and disposes it.
    /// </summary>
    private CancellationTokenSource? _cts;

    /// <summary>
    /// The current loop: set while <see cref="_lifecycle"/> is <see cref="ScanLifecycle.Running"/>
    /// or <see cref="ScanLifecycle.Stopping"/>, so whoever arrives during a stop can still wait for
    /// the loop that stop is waiting for.
    /// </summary>
    private Task? _loopTask;

    /// <summary>
    /// The most recent stop: what a later <see cref="StopAsync"/> waits for while
    /// <see cref="_lifecycle"/> is <see cref="ScanLifecycle.Stopping"/>. It runs to its end whether
    /// or not anyone is still waiting for it.
    /// </summary>
    private Task _stopTask = Task.CompletedTask;

    #endregion

    #region Events

    /// <summary>
    /// Occurs when a device first enters the live set. Unlike the wrapped finder's
    /// own event, this fires only once per device until it is lost and rediscovered —
    /// a later pass that changes the device's metadata raises
    /// <see cref="DeviceUpdated"/> instead.
    /// </summary>
    public event EventHandler<DeviceDiscoveredEventArgs>? DeviceDiscovered;

    /// <summary>
    /// Occurs when a device already in the live set comes back from a pass with different
    /// metadata — a new port name after a replug, a new IP address, a new firmware version
    /// after a flash. The device neither arrived nor went away, so
    /// <see cref="DeviceDiscovered"/> (which fires once per device) and
    /// <see cref="DeviceLost"/> both stay silent; this is the event that lets a consumer
    /// holding its own row for the device learn that the row is out of date, without
    /// polling <see cref="Devices"/> and without trading away the default identity's
    /// survival of a port reassignment (#725). A board that was busy and reported only its part
    /// number and serial number keeps the rest of what it reported before.
    /// </summary>
    public event EventHandler<DeviceUpdatedEventArgs>? DeviceUpdated;

    /// <summary>
    /// Occurs when a device leaves the live set after being absent for
    /// <see cref="ContinuousDiscoveryOptions.MissThreshold"/> consecutive passes.
    /// </summary>
    public event EventHandler<DeviceLostEventArgs>? DeviceLost;

    /// <summary>
    /// Occurs when a discovery pass throws. The scan loop continues after the failure;
    /// this event is for surfacing or logging the error.
    /// </summary>
    public event EventHandler<ContinuousDiscoveryErrorEventArgs>? ScanError;

    #endregion

    #region Constructor

    /// <summary>
    /// Initializes a new instance of the <see cref="ContinuousDeviceFinder"/> class.
    /// </summary>
    /// <param name="finder">The finder to run continuously. Required.</param>
    /// <param name="options">
    /// Scan cadence and stale-removal configuration. When null, defaults are used.
    /// The relevant values are captured at construction, so mutating the options object
    /// afterward has no effect.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="finder"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// An option value is out of range (non-positive pass timeout, negative interval, or
    /// a miss threshold below 1).
    /// </exception>
    public ContinuousDeviceFinder(IDeviceFinder finder, ContinuousDiscoveryOptions? options = null)
    {
        _finder = finder ?? throw new ArgumentNullException(nameof(finder));

        options ??= new ContinuousDiscoveryOptions();

        if (options.PassTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), options.PassTimeout, "PassTimeout must be greater than zero.");
        }

        if (options.Interval < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), options.Interval, "Interval must not be negative.");
        }

        if (options.MissThreshold < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), options.MissThreshold, "MissThreshold must be at least 1.");
        }

        _interval = options.Interval;
        _passTimeout = options.PassTimeout;
        _missThreshold = options.MissThreshold;
        _identitySelector = options.IdentitySelector;
        _leaveInnerFinderOpen = options.LeaveInnerFinderOpen;
        _progress = options.Progress;
    }

    #endregion

    #region Public Surface

    /// <summary>
    /// Gets a value indicating whether the continuous scan loop is running.
    /// </summary>
    /// <remarks>
    /// False from the moment <see cref="StopAsync"/> is called, even while it is still waiting for
    /// an in-flight pass to finish.
    /// </remarks>
    public bool IsRunning
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _lifecycle == ScanLifecycle.Running;
            }
        }
    }

    /// <summary>
    /// Gets a point-in-time snapshot of the current live set of discovered devices.
    /// The returned list is a copy and is safe to enumerate from any thread.
    /// </summary>
    public IReadOnlyList<IDeviceInfo> Devices
    {
        get
        {
            lock (_devicesLock)
            {
                var snapshot = new List<IDeviceInfo>(_devices.Count);
                foreach (var tracked in _devices.Values)
                {
                    snapshot.Add(tracked.Info);
                }

                return snapshot;
            }
        }
    }

    /// <summary>
    /// Starts the continuous scan loop on a background task.
    /// </summary>
    /// <remarks>
    /// Start never blocks. Called while a <see cref="StopAsync"/> is still waiting for the
    /// previous loop to exit (its pass is still inside the wrapped finder), it does not throw and
    /// does not run a second loop beside the first: <see cref="IsRunning"/> is true as soon as it
    /// returns, and the new loop begins its first pass once the previous loop has exited. The
    /// wrapped finder therefore never sees two passes from this instance at once.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The finder has been disposed.</exception>
    /// <exception cref="InvalidOperationException">The loop is already running.</exception>
    public void Start()
    {
        // Check disposed inside the lock so a concurrent Dispose (which changes the lifecycle
        // under the same lock) cannot slip in between the check and launching the loop.
        lock (_lifecycleLock)
        {
            ThrowIfDisposed();

            if (_lifecycle == ScanLifecycle.Running)
            {
                throw new InvalidOperationException("Continuous discovery is already running.");
            }

            // Idle has no previous loop. Stopping does, and it may still be inside a pass.
            var previousLoop = _loopTask;

            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            // The handlers of every later pass run on this loop. They must not take part in an
            // operation on a device that the caller happens to hold now.
            _loopTask = CallerContextFree.Run(() => ScanLoopAfterAsync(previousLoop, token));
            TransitionTo(ScanLifecycle.Running);
        }
    }

    /// <summary>
    /// Stops the continuous scan loop and waits for it to stop, cancelling any in-flight pass.
    /// Safe to call when not running. Does not clear the live set.
    /// </summary>
    /// <remarks>
    /// A call made while an earlier stop is still waiting waits for the same loop, so every
    /// returned task completes successfully only once the loop has actually exited.
    /// <para>
    /// The pass it cancels gives up on a serial probe instead of waiting for it, so that probe can
    /// still be closing its port when this returns. The same holds after a dispose. Connecting right
    /// away is safe: <see cref="Communication.Transport.SerialStreamTransport.ConnectAsync"/>, through
    /// which this library makes every serial device connection, waits for the probe. A program that
    /// opens the port in another way has to allow for it.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">
    /// Abandons the wait, not the stop: the loop is cancelled all the same, and exits as soon as its
    /// in-flight pass returns. Call again to wait for that.
    /// </param>
    /// <returns>A task that completes once the loop has stopped.</returns>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled before the loop had exited.
    /// </exception>
    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task stopTask;

        lock (_lifecycleLock)
        {
            switch (_lifecycle)
            {
                case ScanLifecycle.Running:
                    var cts = _cts!;
                    _cts = null;
                    TransitionTo(ScanLifecycle.Stopping);

                    // CancelAsync runs the token's callbacks on the thread pool, so nothing of the
                    // wrapped finder's runs on this thread or under this lock.
                    stopTask = _stopTask = FinishStopAsync(cts, _loopTask!);
                    break;

                case ScanLifecycle.Stopping:
                    stopTask = _stopTask;
                    break;

                default:
                    return Task.CompletedTask;
            }
        }

        return stopTask.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Ends the loop a stop has just claimed and settles the lifecycle.
    /// </summary>
    private async Task FinishStopAsync(CancellationTokenSource cts, Task loopTask)
    {
        await EndLoopAsync(cts, loopTask).ConfigureAwait(false);

        lock (_lifecycleLock)
        {
            // A Start during the wait has already moved on to a newer loop, and a Dispose has
            // ended the lifecycle; either way this stop has nothing left to settle.
            if (_lifecycle == ScanLifecycle.Stopping && ReferenceEquals(_loopTask, loopTask))
            {
                _loopTask = null;
                TransitionTo(ScanLifecycle.Idle);
            }
        }
    }

    /// <summary>
    /// Cancels and disposes <paramref name="cts"/>, when the caller owns one, and waits for
    /// <paramref name="loopTask"/> to exit.
    /// </summary>
    /// <remarks>
    /// Never throws: a fault in a cancellation callback is the wrapped finder's, and how the loop
    /// ended does not matter to whoever is ending it. Never captures a context either, so a caller
    /// may block on it.
    /// </remarks>
    private static async Task EndLoopAsync(CancellationTokenSource? cts, Task? loopTask)
    {
        if (cts != null)
        {
            await cts.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        if (loopTask != null)
        {
            await loopTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        cts?.Dispose();
    }

    /// <summary>
    /// Makes the one lifecycle change, refusing any the table below does not list. Callers hold
    /// <see cref="_lifecycleLock"/> and have already checked the state they are leaving, so a
    /// refusal is a defect in this class rather than a race a caller can lose.
    /// </summary>
    private void TransitionTo(ScanLifecycle next)
    {
        var allowed = (_lifecycle, next) switch
        {
            (ScanLifecycle.Idle, ScanLifecycle.Running) => true,
            (ScanLifecycle.Running, ScanLifecycle.Stopping) => true,
            (ScanLifecycle.Stopping, ScanLifecycle.Idle) => true,

            // A Start during a stop: the new loop waits for the old one to exit first.
            (ScanLifecycle.Stopping, ScanLifecycle.Running) => true,

            (ScanLifecycle.Idle or ScanLifecycle.Running or ScanLifecycle.Stopping, ScanLifecycle.Disposed) => true,
            _ => false,
        };

        if (!allowed)
        {
            throw new InvalidOperationException(
                $"Continuous discovery cannot move from {_lifecycle} to {next}.");
        }

        _lifecycle = next;
    }

    #endregion

    #region Reconciliation

    /// <summary>
    /// Reconciles the live set against the devices returned by a single discovery pass:
    /// adds and announces newly seen devices, refreshes and announces changed metadata for
    /// devices still present,
    /// and increments the miss count for absent devices — removing and announcing those that
    /// have now missed <see cref="ContinuousDiscoveryOptions.MissThreshold"/> consecutive passes.
    /// A pass whose results are only partial counts no misses at all, because absence from an
    /// unfinished list says nothing about a device.
    /// Exposed internally so the dedup/stale logic can be unit-tested without timing.
    /// </summary>
    /// <param name="passResults">Devices observed in the most recent pass.</param>
    /// <param name="busyPorts">
    /// Ports the finder found present but already open, or <see langword="null"/> when it cannot
    /// report that. A tracked device on one of these has not gone away — the probe just could not
    /// reach it — so it keeps its place in the live set instead of counting a miss (issue #532).
    /// </param>
    /// <param name="resultsMayBePartial">
    /// <see langword="true"/> when the pass ended before it could finish, so
    /// <paramref name="passResults"/> is only the part it managed to collect. Absence from a
    /// partial list is no evidence that a device went away, so no miss is counted and no device
    /// is removed: the devices this pass did not reach keep their place in the live set. The
    /// devices it did find are still added and still refreshed, because seeing a device is
    /// positive evidence whether or not the pass finished.
    /// </param>
    /// <returns>
    /// What the pass changed, for <see cref="ContinuousDiscoveryOptions.Progress"/>. The counts
    /// are produced whether or not a sink is configured: they cost a few comparisons per known
    /// device, and computing them always keeps one code path.
    /// </returns>
    internal DiscoveryPassChanges Reconcile(
        IReadOnlyCollection<IDeviceInfo> passResults,
        IReadOnlyCollection<BusyPort>? busyPorts = null,
        bool resultsMayBePartial = false)
    {
        var newlyDiscovered = new List<IDeviceInfo>();
        var updated = new List<(IDeviceInfo Previous, IDeviceInfo Current)>();
        var lost = new List<IDeviceInfo>();
        int devicesSeen;

        lock (_devicesLock)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var found in passResults)
            {
                if (found == null)
                {
                    continue;
                }

                var device = found;
                var key = GetIdentity(device);
                seen.Add(key);

                if (_devices.TryGetValue(key, out var tracked))
                {
                    device = FillInWhatABusyBoardLeftOut(tracked.Info, device);

                    // Already known — refresh metadata (IP, port, power state, etc. can
                    // change between passes) and clear the miss counter.
                    //
                    // The device neither arrived nor went away, so neither DeviceDiscovered nor
                    // DeviceLost says what happened and a consumer holding its own row for this
                    // device would otherwise have to poll Devices to notice the row went stale.
                    // So the refresh raises DeviceUpdated, carrying both the metadata the live
                    // set held and the metadata the pass returned (#725). The pending list is
                    // also what the pass report counts, so the number of DeviceUpdated events a
                    // pass raised and its MetadataUpdates count cannot drift apart.
                    if (MetadataDiffers(tracked.Info, device))
                    {
                        updated.Add((tracked.Info, device));
                    }

                    tracked.Info = device;
                    tracked.MissCount = 0;

                    // Actually seeing the device proves it is there, so a later spell of
                    // unverifiable rescues starts from scratch.
                    tracked.WeakRescueCount = 0;
                }
                else
                {
                    _devices[key] = new TrackedDevice(device);
                    newlyDiscovered.Add(device);
                }
            }

            // A pass that ran out of time can hand back only the part of the system it reached.
            // SerialDeviceFinder does exactly that: it catches the pass cancellation and returns
            // the port probes that had already finished. Treating absence from that list as a
            // miss removes devices that are still plugged in, and at MissThreshold 1 it removes
            // them on the first such pass. So a partial pass counts no misses at all: the
            // devices it did not reach keep their place and their miss counts, and the next pass
            // that actually finishes decides whether they are gone.
            // Which tracked devices this pass is allowed to age toward removal: all of them after
            // a pass that finished, none after a partial one.
            var devicesToAge = resultsMayBePartial
                ? Enumerable.Empty<KeyValuePair<string, TrackedDevice>>()
                : _devices;

            List<string>? toRemove = null;
            foreach (var pair in devicesToAge)
            {
                if (seen.Contains(pair.Key))
                {
                    continue;
                }

                var tracked = pair.Value;

                // A device sitting on a port that is present but already open has not gone
                // anywhere -- the probe simply could not ask it, because something (very often
                // the caller's own application, using this very device) holds the port. Counting
                // that as a miss is what made an in-use device disappear from discovery and come
                // back on disconnect (issue #532).
                //
                // This only rescues a device already in the live set: the identity comes from the
                // pass that found it while the port was free, so nothing is being invented. A
                // genuine removal takes the port out of enumeration entirely, no busy report is
                // produced for it, and DeviceLost fires exactly as before.
                if (busyPorts != null)
                {
                    var rescue = ClassifyBusyRescue(tracked.Info, busyPorts);

                    // A location match is evidence about the physical device, so it can hold the
                    // device indefinitely -- which it must, because the case this exists for
                    // (your own app using the device) has no time limit.
                    // MissThreshold counts CONSECUTIVE misses -- the doc comment above says so and
                    // the default of 2 exists to tolerate one dropped response. A rescue is
                    // explicitly not a miss, so leaving a stale count behind silently voided that
                    // tolerance: miss, rescue, miss would fire DeviceLost after a single real miss
                    // following a pass in which the device was affirmatively confirmed present.
                    if (rescue == BusyRescue.LocationConfirmed)
                    {
                        tracked.MissCount = 0;
                        tracked.WeakRescueCount = 0;
                        continue;
                    }

                    // A name-only match is not evidence about the device at all: an OS port name
                    // is a lease, and neither side could offer a location to check it against. On
                    // that basis the rescue is BOUNDED -- otherwise a removed device whose name
                    // stayed occupied would never be reported lost, which is the failure this
                    // whole mechanism must not cause. Past the bound it falls back to ordinary
                    // miss counting, i.e. exactly the behaviour before any of this existed.
                    // The weak branch clears it too, for the same reason: this pass was not a
                    // miss either. It cannot rescue forever -- WeakRescueCount is the bound, and
                    // unlike MissCount it survives across rescues, so the budget still runs out.
                    if (rescue == BusyRescue.NameOnly &&
                        tracked.WeakRescueCount < MaxWeakBusyRescues)
                    {
                        tracked.MissCount = 0;
                        tracked.WeakRescueCount++;
                        continue;
                    }
                }

                tracked.MissCount++;
                if (tracked.MissCount >= _missThreshold)
                {
                    (toRemove ??= new List<string>()).Add(pair.Key);
                    lost.Add(tracked.Info);
                }
            }

            if (toRemove != null)
            {
                foreach (var key in toRemove)
                {
                    _devices.Remove(key);
                }
            }

            devicesSeen = seen.Count;
        }

        // Raise events outside the lock so subscriber callbacks cannot deadlock against
        // a concurrent Devices read or a subsequent Reconcile. Each callback is guarded
        // so one throwing subscriber neither suppresses sibling notifications nor kills
        // the continuous scan loop (matching the finders' "swallow subscriber exceptions"
        // contract); the exception is surfaced via ScanError instead.
        //
        // Within a pass the order is arrivals, then changes, then departures, so a consumer
        // applying them in order never sees an update for a device it has not been told about.
        foreach (var device in newlyDiscovered)
        {
            SafeRaise(DeviceDiscovered, new DeviceDiscoveredEventArgs(device), nameof(DeviceDiscovered));
        }

        foreach (var change in updated)
        {
            SafeRaise(DeviceUpdated, new DeviceUpdatedEventArgs(change.Previous, change.Current), nameof(DeviceUpdated));
        }

        foreach (var device in lost)
        {
            SafeRaise(DeviceLost, new DeviceLostEventArgs(device), nameof(DeviceLost));
        }

        return new DiscoveryPassChanges(
            devicesSeen,
            newlyDiscovered.Count,
            updated.Count,
            lost.Count);
    }

    /// <summary>
    /// Whether a device the live set already holds came back from a pass with different metadata.
    /// </summary>
    /// <remarks>
    /// Every member of <see cref="IDeviceInfo"/> that describes the device is compared, because
    /// each of them can change between passes without the device arriving or going away: a WiFi
    /// device gets a new IP from the router, a serial device gets a new port name after a
    /// re-enumeration, a device reports itself powered off. A finder that hands back the same
    /// instance twice — the common case for a cached pass result — is settled by the reference
    /// check and costs nothing.
    /// <para>
    /// <see cref="IDeviceInfo.LocalInterfaceAddress"/> is deliberately excluded, because it
    /// records which local NIC happened to hear the device rather than anything about the device.
    /// <see cref="WifiDeviceFinder"/> broadcasts on every interface in parallel and keeps
    /// whichever reply arrives first, so on a multi-homed host — a laptop on Wi-Fi with a wired
    /// dock, say — the winner is a race and the field flips from pass to pass while the device
    /// sits still. Comparing it would raise <see cref="DeviceUpdated"/> on every pass and make
    /// the event useless as the redraw trigger it exists to be. A consumer that wants the current
    /// binding hint reads it from <see cref="Devices"/>, which always carries the newest pass's
    /// value.
    /// </para>
    /// </remarks>
    private static bool MetadataDiffers(IDeviceInfo previous, IDeviceInfo current)
    {
        if (ReferenceEquals(previous, current))
        {
            return false;
        }

        return !string.Equals(previous.Name, current.Name, StringComparison.Ordinal)
            || !string.Equals(previous.FriendlyName, current.FriendlyName, StringComparison.Ordinal)
            || !string.Equals(previous.PartNumber, current.PartNumber, StringComparison.Ordinal)
            || !string.Equals(previous.HostName, current.HostName, StringComparison.Ordinal)
            || !string.Equals(previous.SerialNumber, current.SerialNumber, StringComparison.Ordinal)
            || !string.Equals(previous.FirmwareVersion, current.FirmwareVersion, StringComparison.Ordinal)
            || !string.Equals(previous.MacAddress, current.MacAddress, StringComparison.Ordinal)
            || !string.Equals(previous.PortName, current.PortName, StringComparison.Ordinal)
            || !string.Equals(previous.DevicePath, current.DevicePath, StringComparison.Ordinal)
            || !string.Equals(previous.LocationKey, current.LocationKey, StringComparison.Ordinal)
            || !Equals(previous.IpAddress, current.IpAddress)
            || previous.Port != current.Port
            || previous.Type != current.Type
            || previous.IsPowerOn != current.IsPowerOn
            || previous.ConnectionType != current.ConnectionType;
    }

    /// <summary>
    /// Completes the short answer of a board that was streaming or recording with what the same
    /// board reported before.
    /// </summary>
    /// <remarks>
    /// Such a board refuses the status request and reports only its part number and serial number
    /// (issue #1232). The members that answer leaves blank did not change, they were not asked. A
    /// whole answer always states the firmware version, so a blank one is what marks the short
    /// answer; every other answer is taken as it is, also when a name is gone.
    /// </remarks>
    private static IDeviceInfo FillInWhatABusyBoardLeftOut(IDeviceInfo known, IDeviceInfo current)
    {
        if (current is not DeviceInfo { ConnectionType: ConnectionType.Serial } answer
            || !string.IsNullOrWhiteSpace(answer.FirmwareVersion)
            || string.IsNullOrWhiteSpace(known.FirmwareVersion)
            || !string.Equals(known.SerialNumber, answer.SerialNumber, StringComparison.Ordinal))
        {
            return current;
        }

        return answer with
        {
            FirmwareVersion = known.FirmwareVersion,
            FriendlyName = answer.FriendlyName ?? known.FriendlyName,
            HostName = answer.HostName ?? known.HostName
        };
    }

    /// <summary>
    /// Computes the identity key for a device using the configured selector, or the
    /// default per-transport identity when no selector was supplied.
    /// </summary>
    private string GetIdentity(IDeviceInfo device)
    {
        if (_identitySelector != null)
        {
            var key = _identitySelector(device);

            // A null/empty key would collapse every such device onto one dictionary entry,
            // silently breaking dedup and DeviceLost. Fall back to the built-in per-transport
            // identity rather than corrupting the live set.
            if (!string.IsNullOrWhiteSpace(key))
            {
                return key;
            }
        }

        return DefaultIdentity(device);
    }

    /// <summary>
    /// Computes a stable per-transport identity for a device. The connection type is
    /// combined with the most stable available discriminator for that transport, so the
    /// same physical device seen on two transports is tracked as two distinct entries.
    /// The discriminator preference per transport is:
    /// <list type="bullet">
    /// <item><description>WiFi — MAC address, then serial number, then IP address.</description></item>
    /// <item><description>Serial — serial number (survives COM-port reassignment), then port name.</description></item>
    /// <item><description>HID — device path (bootloaders may report empty/duplicate serials), then serial number.</description></item>
    /// </list>
    /// Each preference falls back to the device name as a last resort. Internal for testing.
    /// </summary>
    /// <param name="device">The device to identify.</param>
    /// <returns>A non-null identity key.</returns>
    internal static string DefaultIdentity(IDeviceInfo device)
    {
        string discriminator = device.ConnectionType switch
        {
            ConnectionType.Wifi =>
                !string.IsNullOrWhiteSpace(device.MacAddress) ? "mac:" + device.MacAddress!.ToLowerInvariant()
                : !string.IsNullOrWhiteSpace(device.SerialNumber) ? "sn:" + device.SerialNumber
                : device.IpAddress != null ? "ip:" + device.IpAddress
                : "name:" + (device.Name ?? string.Empty),

            ConnectionType.Serial =>
                !string.IsNullOrWhiteSpace(device.SerialNumber) ? "sn:" + device.SerialNumber
                : !string.IsNullOrWhiteSpace(device.PortName) ? "port:" + device.PortName
                : "name:" + (device.Name ?? string.Empty),

            ConnectionType.Hid =>
                !string.IsNullOrWhiteSpace(device.DevicePath) ? "path:" + device.DevicePath
                : !string.IsNullOrWhiteSpace(device.SerialNumber) ? "sn:" + device.SerialNumber
                : "name:" + (device.Name ?? string.Empty),

            _ =>
                !string.IsNullOrWhiteSpace(device.MacAddress) ? "mac:" + device.MacAddress!.ToLowerInvariant()
                : !string.IsNullOrWhiteSpace(device.DevicePath) ? "path:" + device.DevicePath
                : !string.IsNullOrWhiteSpace(device.PortName) ? "port:" + device.PortName
                : !string.IsNullOrWhiteSpace(device.SerialNumber) ? "sn:" + device.SerialNumber
                : "name:" + (device.Name ?? string.Empty),
        };

        return device.ConnectionType + "|" + discriminator;
    }

    #endregion

    #region Scan Loop

    /// <summary>
    /// Runs <see cref="ScanLoopAsync"/> once <paramref name="previousLoop"/>, a loop a stop has
    /// cancelled but that has not exited yet, is gone. That is what keeps a <see cref="Start"/>
    /// issued during a stop from putting a second pass on the wrapped finder beside the first.
    /// </summary>
    private async Task ScanLoopAfterAsync(Task? previousLoop, CancellationToken cancellationToken)
    {
        if (previousLoop != null)
        {
            // How the previous loop ended is the business of the stop that was waiting for it.
            await previousLoop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await ScanLoopAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs discovery passes until cancellation, reconciling the live set after each pass.
    /// Each pass gets <see cref="ContinuousDiscoveryOptions.PassTimeout"/> as its timeout and the
    /// loop token as its cancellation token, so the timeout bounds the pass and a stop/dispose
    /// interrupts an in-flight pass promptly.
    /// </summary>
    private async Task ScanLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            IReadOnlyList<IDeviceInfo>? results = null;
            var outcome = DiscoveryPassOutcome.Completed;
            var answeredNothing = false;
            var changes = default(DiscoveryPassChanges);
            IReadOnlyCollection<BusyPort>? busyPorts = null;

            try
            {
                results = await _finder.DiscoverAsync(_passTimeout, cancellationToken).ConfigureAwait(false) ?? [];
            }
            catch (OperationCanceledException)
            {
                // Loop-token cancellation means stop/dispose — exit the loop. A finder that
                // answers its timeout by throwing, rather than returning what it collected, is
                // treated as a skipped pass: leave results null so we don't fabricate losses.
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                // The pass ran out of time and the finder answered by throwing, so there is
                // no list at all. Nothing is reconciled, and the pass is degraded.
                answeredNothing = true;
            }
            catch (Exception ex)
            {
                outcome = DiscoveryPassOutcome.Failed;
                SafeScanError(ex);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            // Whether the list is a census or only the part of the system the pass reached is
            // the FINDER's to report, never something to infer from the pass deadline having
            // elapsed. WifiDeviceFinder and MdnsDeviceFinder have no natural end: their
            // DiscoverAsync listens until the timeout elapses and then returns a COMPLETE answer, so for them the deadline elapses on every healthy pass.
            // Reading that as "incomplete" marked every pass partial, and a pass that is always
            // partial can never age a device out — DeviceLost stopped firing altogether for
            // every WiFi and mDNS device.
            //
            // Taken unconditionally, and exactly once per pass: the flag is single-use like the
            // busy-port report, so a pass that skipped reconciliation must still drain it rather
            // than leave it to be answered by the next pass.
            var resultsWerePartial = answeredNothing
                || ((_finder as IPartialResultReporter)?.TakeResultsWerePartialFromLastPass() ?? false);

            // A pass that raised an exception keeps Failed: that is the more specific thing to
            // say about it, and the exception itself went to ScanError.
            if (outcome == DiscoveryPassOutcome.Completed && resultsWerePartial)
            {
                outcome = DiscoveryPassOutcome.TimedOut;
            }

            // Backstop: Reconcile guards individual subscriber callbacks, but a custom
            // identity selector could also throw. Neither must terminate the loop.
            if (results != null)
            {
                try
                {
                    // Taken once, and handed to both the reconciliation and the report: the
                    // observation is single-use (BusyPortLedger.TakePortsFromLastPass).
                    busyPorts = (_finder as IBusyPortReporter)?.TakeBusyPortsFromLastPass();
                    changes = Reconcile(
                        results,
                        busyPorts,
                        // A truncated pass answered with whatever it had collected when its time
                        // ran out, which is not the whole system. Its list is evidence about the
                        // devices in it and about nothing else.
                        resultsMayBePartial: resultsWerePartial);
                }
                catch (Exception ex)
                {
                    // A reconciliation that threw part-way through can say nothing reliable about
                    // what the pass changed, so the report carries the failure and no counts.
                    outcome = DiscoveryPassOutcome.Failed;
                    changes = default;
                    SafeScanError(ex);
                }
            }

            // Every outcome above meets here, so there is exactly one report per pass and they
            // arrive in pass order. It sits after reconciliation on purpose: a consumer sees the
            // pass's DeviceDiscovered, DeviceUpdated and DeviceLost events first, then the
            // summary that explains them. A pass that stop or dispose cut short never reaches this point, which is why
            // the reports simply end when discovery ends.
            //
            // The live-set size is read here rather than taken from the reconciliation, so that a
            // pass which skipped reconciliation still reports how many devices are live. A
            // timed-out pass that said "0 devices" while three were on screen would be worse than
            // saying nothing.
            ReportPass(outcome, changes, busyPorts);

            if (!await DelayBetweenPassesAsync(cancellationToken).ConfigureAwait(false))
            {
                break;
            }
        }
    }

    /// <summary>
    /// The number of devices in the live set, without copying it the way
    /// <see cref="Devices"/> does.
    /// </summary>
    private int CurrentDeviceCount
    {
        get
        {
            lock (_devicesLock)
            {
                return _devices.Count;
            }
        }
    }

    /// <summary>
    /// Hands one pass report to the caller's sink without letting the sink affect the scan loop.
    /// </summary>
    /// <remarks>
    /// A faulty report handler is routed to <see cref="ScanError"/>, which is where this class
    /// already sends a faulty <see cref="DeviceDiscovered"/>, <see cref="DeviceUpdated"/> or
    /// <see cref="DeviceLost"/> handler,
    /// and <see cref="SafeScanError"/> swallows a faulty <see cref="ScanError"/> handler in turn.
    /// So a consumer drawing a status line can neither stop discovery nor lose the devices the
    /// pass found; the events for them were raised before this runs.
    /// </remarks>
    private void ReportPass(
        DiscoveryPassOutcome outcome,
        DiscoveryPassChanges changes,
        IReadOnlyCollection<BusyPort>? busyPorts)
    {
        var progress = _progress;
        if (progress == null)
        {
            // Nothing to tell, and nothing is read: a caller that configured no sink does not pay
            // for the live-set lock below.
            return;
        }

        var report = new DiscoveryPassReport
        {
            Outcome = outcome,
            DevicesSeen = changes.DevicesSeen,
            NewDevices = changes.NewDevices,
            MetadataUpdates = changes.MetadataUpdates,
            LostDevices = changes.LostDevices,
            LiveDeviceCount = CurrentDeviceCount,
            NextPassDelay = _interval,
            BusyPorts = ToPublicBusyPorts(busyPorts)
        };

        try
        {
            progress.Report(report);
        }
        catch (Exception ex)
        {
            SafeScanError(ex);
        }
    }

    /// <summary>
    /// Turns the finder's busy-port observation into the report's public list: one entry per port
    /// name, holders merged by process ID, sorted by port name.
    /// </summary>
    /// <remarks>
    /// <see cref="AllTransportsDeviceFinder"/> aggregates every transport's report, so one port can
    /// appear more than once; the report lists it once. Such a port is
    /// <see cref="BusySerialPortReason.AccessDenied"/> only when no entry for it says otherwise:
    /// a known holder, or an entry that found the port in use, is positive evidence that the port
    /// is held.
    /// </remarks>
    internal static IReadOnlyList<BusySerialPort> ToPublicBusyPorts(IReadOnlyCollection<BusyPort>? busyPorts)
    {
        if (busyPorts == null || busyPorts.Count == 0)
        {
            return Array.Empty<BusySerialPort>();
        }

        return busyPorts
            .GroupBy(p => p.PortName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new BusySerialPort
            {
                PortName = g.First().PortName,
                Holders = g
                    .SelectMany(p => p.Holders ?? Array.Empty<SerialPortHolder>())
                    .GroupBy(h => h.ProcessId)
                    .Select(h => h.First())
                    .ToArray(),
                Reason = g.All(p => p.Reason == BusySerialPortReason.AccessDenied
                        && (p.Holders == null || p.Holders.Count == 0))
                    ? BusySerialPortReason.AccessDenied
                    : BusySerialPortReason.InUse
            })
            .ToArray();
    }

    /// <summary>
    /// Waits the configured inter-pass interval, returning false if cancellation was
    /// requested during (or before) the wait so the loop can exit promptly.
    /// </summary>
    private async Task<bool> DelayBetweenPassesAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (_interval <= TimeSpan.Zero)
        {
            return true;
        }

        try
        {
            await Task.Delay(_interval, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    #endregion

    #region Event Raisers

    /// <summary>How much a busy port can be trusted to speak for a tracked device.</summary>
    private enum BusyRescue
    {
        /// <summary>No busy port matches this device.</summary>
        None = 0,

        /// <summary>The port name matches, but no location was available on one or both sides.</summary>
        NameOnly,

        /// <summary>The port name matches and both sides agree on the USB physical location.</summary>
        LocationConfirmed,
    }

    /// <summary>
    /// How strongly the busy report vouches for <paramref name="device"/> still being present.
    /// </summary>
    private static BusyRescue ClassifyBusyRescue(
        IDeviceInfo device,
        IReadOnlyCollection<BusyPort> busyPorts)
    {
        var port = device?.PortName;
        if (string.IsNullOrEmpty(port))
        {
            return BusyRescue.None;
        }

        // EVERY matching report is considered, not just the first. Since the composite finder
        // aggregates across transports, one port name can now be reported more than once, and
        // returning on the first match let an entry that happened to carry no location suppress
        // a later one that would have confirmed it.
        var sawNameOnly = false;
        var sawLocationConfirmed = false;
        var sawLocationMismatch = false;

        foreach (var busy in busyPorts)
        {
            // Ordinal-ignore-case: Windows COM names are case-insensitive, and the POSIX device
            // paths this also sees never differ by case alone.
            if (!string.Equals(busy.PortName, port, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (busy.LocationKey == null || device!.LocationKey == null)
            {
                sawNameOnly = true;
                continue;
            }

            // The location is a physical POSITION, not a device identity: it confirms the port is
            // the same one, not that the same unit is behind it. A different device plugged into
            // the same hub position still matches. That residual is inherent -- the serial number
            // is only readable by opening the port, which is exactly what cannot be done here.
            if (string.Equals(busy.LocationKey, device.LocationKey, StringComparison.Ordinal))
            {
                sawLocationConfirmed = true;
                continue;
            }

            sawLocationMismatch = true;
        }

        // A mismatch POISONS the whole classification, including an otherwise-confirming report.
        // It is the one piece of NEGATIVE evidence available here -- a reporter positively placing
        // this port somewhere the device is not -- and the asymmetry decides it: rescuing wrongly
        // on the location-confirmed path is unbounded, so a contradiction keeping an absent device
        // alive lasts forever, while declining wrongly costs a miss that MissThreshold absorbs.
        //
        // Returning early on the first confirming report would have skipped this check, which is
        // the inconsistency this replaces: contradiction was already fail-safe everywhere else.
        if (sawLocationMismatch)
        {
            return BusyRescue.None;
        }

        if (sawLocationConfirmed)
        {
            return BusyRescue.LocationConfirmed;
        }

        return sawNameOnly ? BusyRescue.NameOnly : BusyRescue.None;
    }

    /// <summary>
    /// Raises an event of the live set, routing any subscriber exception to <see cref="ScanError"/>
    /// so a single faulty handler can neither suppress sibling notifications nor terminate the scan
    /// loop.
    /// </summary>
    private void SafeRaise<TArgs>(EventHandler<TArgs>? handler, TArgs args, string eventName) =>
        EventRaiser.Raise(handler, this, args, eventName, static (finder, _, error) => finder.SafeScanError(error));

    /// <summary>
    /// Raises <see cref="ScanError"/>, swallowing any exception thrown by a
    /// <see cref="ScanError"/> subscriber — error reporting must never terminate the loop.
    /// </summary>
    private void SafeScanError(Exception exception) =>
        EventRaiser.Raise(
            ScanError,
            this,
            new ContinuousDiscoveryErrorEventArgs(exception),
            nameof(ScanError),
            onSubscriberThrew: null);

    #endregion

    #region IDisposable

    /// <summary>
    /// Throws <see cref="ObjectDisposedException"/> if this instance has been disposed.
    /// </summary>
    private void ThrowIfDisposed()
    {
        if (_lifecycle == ScanLifecycle.Disposed)
        {
            throw new ObjectDisposedException(nameof(ContinuousDeviceFinder));
        }
    }

    /// <summary>
    /// Stops the scan loop and releases resources, without blocking the calling thread. Unless
    /// <see cref="ContinuousDiscoveryOptions.LeaveInnerFinderOpen"/> was set, the wrapped
    /// finder is also disposed.
    /// </summary>
    /// <remarks>
    /// Waits at most <see cref="ContinuousDiscoveryOptions.PassTimeout"/> for an in-flight pass to
    /// return. A pass that ignores cancellation and outlasts that wait does not hold disposal up,
    /// and it does not have the wrapped finder disposed underneath it either: the finder is
    /// disposed when that pass returns.
    /// </remarks>
    /// <returns>A task that completes when disposal has finished, or that wait has run out.</returns>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await BeginDispose().WaitAsync(_passTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The pass is still inside the finder; the shutdown finishes when it comes back.
        }
    }

    /// <summary>
    /// Does what <see cref="DisposeAsync"/> does, blocking the calling thread for as long as that
    /// would take. Prefer <see cref="DisposeAsync"/> on a thread that must not block, such as a UI
    /// thread.
    /// </summary>
    /// <inheritdoc cref="DisposeAsync" path="/remarks"/>
    public void Dispose() => BeginDispose().Wait(_passTimeout);

    /// <summary>
    /// Ends the lifecycle and starts the shutdown behind it, or returns a completed task when the
    /// finder is already disposed.
    /// </summary>
    private Task BeginDispose()
    {
        CancellationTokenSource? cts;
        Task? loopTask;

        // Change the lifecycle under the lock so it cannot race with Start (which checks it under
        // the same lock); also makes disposal idempotent under concurrent calls.
        //
        // During a stop the token source belongs to that stop (it has already cancelled it and
        // disposes it), so _cts is null here; the loop it is waiting for is still in _loopTask,
        // and the shutdown waits for it like any other.
        lock (_lifecycleLock)
        {
            if (_lifecycle == ScanLifecycle.Disposed)
            {
                return Task.CompletedTask;
            }

            cts = _cts;
            loopTask = _loopTask;
            _cts = null;
            _loopTask = null;
            TransitionTo(ScanLifecycle.Disposed);
        }

        return ShutDownAsync(cts, loopTask);
    }

    /// <summary>
    /// Ends the scan loop and then, unless
    /// <see cref="ContinuousDiscoveryOptions.LeaveInnerFinderOpen"/> was set, disposes the wrapped
    /// finder.
    /// </summary>
    /// <remarks>
    /// Waits for the loop as long as it takes. Cancelling the loop token also cancels the pass, so a
    /// well-behaved finder returns promptly; for one that does not, the disposing caller gives up
    /// waiting and this carries on, so a slow probe never runs against a disposed transport.
    /// </remarks>
    private async Task ShutDownAsync(CancellationTokenSource? cts, Task? loopTask)
    {
        await EndLoopAsync(cts, loopTask).ConfigureAwait(false);

        if (!_leaveInnerFinderOpen)
        {
            try
            {
                _finder.Dispose();
            }
            catch
            {
                // Ignore finder disposal faults during shutdown.
            }
        }
    }

    #endregion
}
