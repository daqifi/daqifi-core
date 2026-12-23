using System;
using System.Collections.Generic;

namespace Daqifi.Core.Device.Discovery;

/// <summary>
/// How one continuous discovery pass ended.
/// </summary>
public enum DiscoveryPassOutcome
{
    /// <summary>
    /// The pass ran to the end inside its time budget. The counts on the report say what, if
    /// anything, changed; all of them zero means the pass found exactly what the live set
    /// already held.
    /// </summary>
    Completed = 0,

    /// <summary>
    /// The pass ran out of <see cref="ContinuousDiscoveryOptions.PassTimeout"/> before it had
    /// covered the system, so what it returned is incomplete: a finder that answers cancellation
    /// by throwing returns nothing at all, and a finder that returns what it had collected
    /// returns only part of the system. Either way no device is counted as missing and no device
    /// is removed, so a slow pass never drops a device that is still connected. A device the pass
    /// did find is still added, and a device it found with new metadata is still refreshed.
    /// </summary>
    /// <remarks>
    /// An elapsed pass deadline on its own is NOT this outcome. A finder with no natural end —
    /// <see cref="WifiDeviceFinder"/>, <see cref="MdnsDeviceFinder"/> — listens until the pass
    /// token fires and then hands back a complete answer, so its healthy passes always end at
    /// the deadline and are reported <see cref="Completed"/>. A pass is only incomplete when the
    /// finder says so, or when it returned nothing at all.
    /// </remarks>
    TimedOut = 1,

    /// <summary>
    /// The pass, or the work that folded its results into the live set, raised an exception. The
    /// exception itself goes to <see cref="ContinuousDeviceFinder.ScanError"/>; the counts on the
    /// report are zero, because nothing can be said about a pass that did not finish.
    /// </summary>
    Failed = 2,
}

/// <summary>
/// What one continuous discovery pass did, reported to
/// <see cref="ContinuousDiscoveryOptions.Progress"/> so a consumer can show the difference
/// between discovery that is quiet and discovery that is degraded.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ContinuousDeviceFinder"/> raises an event when a device arrives, when its metadata
/// changes and when it goes away. It raises nothing for a pass that found the same devices,
/// unchanged, as the pass before it, and nothing for a pass that ran out of time. Those two cases
/// look the same to a consumer, and both look the same as a finder that has stopped running
/// (#725). This report separates them: <see cref="Outcome"/> says whether the pass worked, and
/// the counts say what it changed.
/// </para>
/// <para>
/// One report arrives per pass, in pass order, after that pass's
/// <see cref="ContinuousDeviceFinder.DeviceDiscovered"/>,
/// <see cref="ContinuousDeviceFinder.DeviceUpdated"/> and
/// <see cref="ContinuousDeviceFinder.DeviceLost"/> events. A pass that
/// <see cref="ContinuousDeviceFinder.StopAsync"/> or
/// <see cref="ContinuousDeviceFinder.Dispose"/> cuts short reports nothing: the consumer asked
/// discovery to stop, so it knows why the reports end.
/// </para>
/// </remarks>
public readonly record struct DiscoveryPassReport
{
    /// <summary>
    /// Gets how the pass ended.
    /// </summary>
    public required DiscoveryPassOutcome Outcome { get; init; }

    /// <summary>
    /// Gets how many distinct devices the pass returned, counted by identity, so a device the pass listed
    /// twice counts once. Zero for a pass that returned nothing. A pass that ran out of time reports
    /// the part it had collected, which can be fewer devices than are live.
    /// </summary>
    public required int DevicesSeen { get; init; }

    /// <summary>
    /// Gets how many of those devices were not in the live set before this pass. Each one also raised
    /// <see cref="ContinuousDeviceFinder.DeviceDiscovered"/>.
    /// </summary>
    public required int NewDevices { get; init; }

    /// <summary>
    /// Gets how many devices the live set already held came back with different metadata — a new IP
    /// address, a new port name, a new power state, and so on. Each one also raised
    /// <see cref="ContinuousDeviceFinder.DeviceUpdated"/>, which is what a consumer redrawing one
    /// row binds to; this count is the summary of them.
    /// </summary>
    public required int MetadataUpdates { get; init; }

    /// <summary>
    /// Gets how many devices this pass removed from the live set, after
    /// <see cref="ContinuousDiscoveryOptions.MissThreshold"/> consecutive misses. Each one also
    /// raised <see cref="ContinuousDeviceFinder.DeviceLost"/>. Always zero for a pass that did not
    /// finish: a pass that ran out of time counts no miss, because a device missing from an
    /// unfinished list may simply be one the pass never reached.
    /// </summary>
    public required int LostDevices { get; init; }

    /// <summary>
    /// Gets how many devices the live set holds now that the pass is folded in: the size of
    /// <see cref="ContinuousDeviceFinder.Devices"/> at the moment of the report. A pass that did not
    /// finish still reports this, because the devices found earlier are still live. That is why it
    /// can exceed <see cref="DevicesSeen"/> on a timed-out pass.
    /// </summary>
    public required int LiveDeviceCount { get; init; }

    /// <summary>
    /// Gets the pause before the next pass starts, which is
    /// <see cref="ContinuousDiscoveryOptions.Interval"/>. A bounded retry can say "this was the last
    /// attempt" with a zero delay; a continuous loop cannot, because an interval of zero is a
    /// legitimate setting and a pass always follows. A consumer learns that discovery stopped by
    /// stopping it, and the reports then end.
    /// </summary>
    public required TimeSpan NextPassDelay { get; init; }

    private readonly IReadOnlyList<BusySerialPort>? _busyPorts;

    /// <summary>
    /// Gets the serial ports this pass found but did not probe, because another program had them
    /// open, with the holding processes when the platform can tell (issue #1098), or because the
    /// current user has no permission to open them (issue #1210). <see cref="BusySerialPort.Reason"/>
    /// tells the two apart. Empty when no port was busy, or when the finder cannot report busy
    /// ports.
    /// </summary>
    /// <remarks>
    /// A device behind a busy port does not appear in <see cref="DevicesSeen"/>, but a device the
    /// live set already holds on that port can keep its place. Use this list to tell the user why a
    /// device is not found, for example "cat (PID 4242) has /dev/cu.usbmodem1101 open", or, for
    /// <see cref="BusySerialPortReason.AccessDenied"/>, "you have no permission for /dev/ttyACM0;
    /// add your user to the dialout group". A pass that did not reach reconciliation reports an
    /// empty list.
    /// </remarks>
    public IReadOnlyList<BusySerialPort> BusyPorts
    {
        get => _busyPorts ?? Array.Empty<BusySerialPort>();
        // An empty list is stored as null, so a report with no busy port equals one that never
        // set this property: record equality compares the list by reference.
        init => _busyPorts = value is { Count: > 0 } ? value : null;
    }
}
