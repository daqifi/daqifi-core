using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using Daqifi.Core.Device.Discovery;
using Daqifi.Core.Device.Diagnostics;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Export;
using Daqifi.Mcp.Tools;
using Google.Protobuf;
using Microsoft.Extensions.Logging;

namespace Daqifi.Mcp;

/// <summary>
/// Agent-facing facade over <c>Daqifi.Core</c>. Owns device discovery results and the set of
/// connected devices, and translates the high-level tool surface into the real SDK calls
/// (<see cref="DaqifiDeviceRegistry"/>, <see cref="IStreamingDevice"/> channel APIs,
/// <see cref="ISdCardOperations"/>). One instance is shared by all tool calls.
/// </summary>
/// <remarks>
/// The MCP transport may dispatch tool calls concurrently. Serialization is split by what is
/// actually being protected:
/// <list type="bullet">
/// <item><description>
/// <b>Per device</b> — a tool call that sends more than one command is wrapped in
/// <see cref="DaqifiDevice.RunExclusiveAsync{TResult}"/>, so Core holds that device's operation
/// lock for the whole sequence and nothing from another tool call splits it (issue #342). This
/// used to be <see cref="_gate"/>, which had the side effect of serializing every device against
/// every other one; two devices now run genuinely in parallel.
/// </description></item>
/// <item><description>
/// <b>Across the registry</b> — <see cref="_gate"/> is now only what it needs to be: the lock
/// around adding to and removing from the connection registry, where the thing being protected is
/// this agent's own state rather than any one device.
/// </description></item>
/// </list>
/// Read-only introspection takes neither: it snapshots the channel collection, so it never blocks
/// and never folds the live <c>Channels</c> view while the device's consumer thread repopulates it.
/// The live set of connections is owned by a <see cref="DaqifiDeviceRegistry"/> keyed by our own
/// <c>deviceId</c>, which also supplies stale-handle pruning, disposal, and cross-transport
/// duplicate detection (the same unit reached over both USB and WiFi).
/// </remarks>
public sealed class DaqifiAgent
{
    private readonly ServerOptions _options;
    private readonly ILogger<DaqifiAgent> _logger;
    private readonly ConcurrentDictionary<string, IDeviceInfo> _discovered = new(StringComparer.Ordinal);
    private readonly DaqifiDeviceRegistry _registry = new();

    /// <summary>
    /// Serializes changes to the connection registry — connect, disconnect, shutdown. Device-level
    /// serialization is Core's job now (see the class remarks), so this no longer stands between
    /// two tool calls that touch different devices.
    /// </summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// The analog channels of each SD log this server started, by <see cref="RecordingKey"/>.
    /// Firmware 3.9.1 and older do not write them into a <c>.bin</c> log, so nobody else knows them.
    /// </summary>
    private readonly ConcurrentDictionary<string, IReadOnlyList<int>> _recordedChannels =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The finished captures this server wrote to a file, by <see cref="CaptureResult.CaptureId"/>. Their rows
    /// are in the file, not here.
    /// </summary>
    private readonly ConcurrentDictionary<string, StoredCapture> _captures = new(StringComparer.Ordinal);

    /// <summary>The capture that <c>start_capture</c> has running on each device, by device id.</summary>
    private readonly ConcurrentDictionary<string, BackgroundCapture> _running = new(StringComparer.Ordinal);

    /// <summary>
    /// Which digital channels have had a PWM duty cycle actually commanded through
    /// <see cref="SetPwmOutputAsync"/> this session, as opposed to Core's uncommanded
    /// <see cref="DigitalChannel"/> default (#450). Keyed by channel identity so a fresh
    /// connection — which gets fresh channel instances — starts clean without explicit eviction.
    /// </summary>
    private readonly ConditionalWeakTable<IChannel, object> _pwmDutyCommanded = new();

    /// <summary>
    /// Which devices have had a PWM frequency actually commanded through
    /// <see cref="SetPwmOutputAsync"/> this session, as opposed to Core's uncommanded session
    /// default (#450). Keyed by device identity for the same reason as <see cref="_pwmDutyCommanded"/>.
    /// </summary>
    private readonly ConditionalWeakTable<IStreamingDevice, object> _pwmFrequencyCommanded = new();

    /// <summary>
    /// How the stimulus behind <see cref="DriveAndCaptureAsync"/> waits; the real clock when null.
    /// A test seam, for putting the edge coming due and the capture's end in a chosen order.
    /// </summary>
    internal Func<TimeSpan, CancellationToken, Task>? StimulusWait { get; set; }

    /// <summary>Presence-only marker value for the two "commanded" tables above.</summary>
    private static readonly object PwmCommandedMarker = new();

    /// <summary>
    /// Floor for <see cref="DiscoverAsync"/>'s <c>timeoutMs</c> clamp. A timeout below the identify
    /// handshake can never succeed and returns an empty list indistinguishable from "no device
    /// attached" (#448), which is why the floor exists at all; it was 250 ms, below the handshake
    /// time on every run.
    /// </summary>
    /// <remarks>
    /// Originally derived from an ~830 ms bench-measured serial identify. That handshake is now
    /// ~320-430 ms (#486), but the floor is deliberately left at 1000 ms rather than tracked down to
    /// it: the measurement is one macOS host with one candidate port and a warm USB-descriptor
    /// cache, while the number this floor has to cover is the slowest supported path — several
    /// candidate ports, and a platform that still runs an uncached descriptor query per port
    /// (#487). Lowering it on the strength of the fast case is how a caller ends up back at #448's
    /// empty-list-means-nothing-attached, so it should follow #487 rather than lead it.
    /// </remarks>
    internal const int MinDiscoveryTimeoutMs = 1000;

    /// <summary>
    /// Bounds on <c>read_channel_values</c>' wait. The floor covers the one thing a caller cannot
    /// see coming: a device that is not streaming yet sends nothing for the first
    /// 85-110 ms after the start command (bench-measured on a Nyquist over USB, firmware 3.7.2,
    /// six consecutive runs), so a shorter budget expires before the first frame could arrive and
    /// reports every channel as silent — the same wrong answer <see cref="MinDiscoveryTimeoutMs"/>
    /// exists to prevent, and it was measured the same way, by watching a 100 ms budget report
    /// nothing on a healthy device. The ceiling keeps a spot check from holding the device's
    /// operation lock for half a minute.
    /// </summary>
    internal const int MinReadTimeoutMs = 500;

    /// <inheritdoc cref="MinReadTimeoutMs"/>
    internal const int MaxReadTimeoutMs = 30_000;

    /// <summary>
    /// Bounds on a <c>capture_samples</c> window. The floor is the same stream-start cost
    /// <see cref="MinReadTimeoutMs"/> covers: a capture that has to start the stream spends its
    /// first ~100 ms with nothing arriving, so a window much shorter than this returns an empty
    /// capture from a working device. A capture holds the device exclusively for its whole duration
    /// (see <see cref="RunLiveCaptureAsync"/>), so the ceiling is what stops one tool call from
    /// owning the device indefinitely; an agent wanting more takes several captures.
    /// </summary>
    internal const int MinCaptureDurationMs = 250;

    /// <inheritdoc cref="MinCaptureDurationMs"/>
    internal const int MaxCaptureDurationMs = 60_000;

    /// <summary>
    /// Ceiling on the rows one capture returns. Every row travels to the agent as JSON, so this is
    /// a limit on the answer's size rather than on the device: 10,000 rows is a 10-second capture
    /// at 1 kHz, and past that an agent wants a file (<c>exportCsv</c>, or SD logging plus
    /// <c>download_sd_file</c>) rather than a tool result.
    /// </summary>
    internal const int MaxCaptureRows = 10_000;

    /// <summary>
    /// Ceiling on a <c>start_capture</c> window. Nobody waits for the call and it can be stopped, so
    /// this only bounds a capture that everybody forgot: at 1 kHz on four channels, a day is 10 GB.
    /// </summary>
    internal const int MaxBackgroundCaptureDurationMs = 24 * 60 * 60 * 1000;

    /// <summary>
    /// Samples a capture can fall behind before Core drops the oldest. Core's default of 4096 is a quarter
    /// of a second of 16 channels at 1 kHz, and a busy machine or a slow disk pauses longer than that. This
    /// is 16 s of it, and at most some tens of megabytes, only while the capture is behind.
    /// </summary>
    private const int LiveBufferSamples = 256 * 1024;

    /// <summary>How long <c>start_capture</c> waits for data before it answers without any.</summary>
    private static readonly TimeSpan FirstSampleTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long letting go of a device waits for the capture on it to finish its file.</summary>
    private static readonly TimeSpan CaptureStopTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Write buffer for the CSV a download exports. An exported CSV is several times the size of
    /// the log it came from — a row per timestamp, a column per channel — so it is worth more than
    /// the 4 KB a <see cref="FileStream"/> defaults to.
    /// </summary>
    /// <remarks>
    /// Deliberately its own number rather than <see cref="SdCardParseOptions.BufferSize"/>: that
    /// one is how much of the raw log is read at a time, this one is how much CSV is held before
    /// it goes to disk. They happen to be equal today, and nothing should have to keep them that
    /// way.
    /// </remarks>
    private const int CsvWriteBufferBytes = 64 * 1024;

    /// <summary>
    /// Clamps a caller-supplied discovery timeout to <c>[<see cref="MinDiscoveryTimeoutMs"/>, 30_000]</c>
    /// ms. Anything below the floor returns empty before the device can ever answer —
    /// indistinguishable from "nothing is attached" (#448); see <see cref="MinDiscoveryTimeoutMs"/>
    /// for how that floor is chosen. Serial probing can settle and return before the full budget;
    /// <see cref="WifiDeviceFinder"/> listens for the whole window regardless (its receive loop runs
    /// until the timeout cancels it), so this floor mainly rejects budgets that could never have
    /// succeeded rather than guaranteeing an early return.
    /// </summary>
    internal static TimeSpan ClampDiscoveryTimeout(int timeoutMs) =>
        TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, MinDiscoveryTimeoutMs, 30_000));

    public DaqifiAgent(ServerOptions options, ILogger<DaqifiAgent>? logger = null)
    {
        _options = options;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<DaqifiAgent>.Instance;
    }

    // ---------------------------------------------------------------- discovery

    /// <remarks>
    /// The enabled transports run concurrently, so the call costs the slower transport's window
    /// rather than the sum of both (#488). That matters because <see cref="WifiDeviceFinder"/>
    /// listens for its whole budget by design, so running it before serial used to add its full
    /// timeout to every pass — on the first tool call of every session.
    /// A timeout returns whatever answered (empty if nothing did), while cancelling the token throws
    /// <see cref="OperationCanceledException"/> without waiting out the window.
    /// </remarks>
    public Task<DiscoveryResult> DiscoverAsync(
        int timeoutMs, bool wifi, bool serial, CancellationToken cancellationToken) =>
        DiscoverAsync(
            CreateTransportFinders(wifi, serial, _options), ClampDiscoveryTimeout(timeoutMs), cancellationToken);

    /// <summary>One discovery pass over the given finders, which it disposes. Internal for testing.</summary>
    internal async Task<DiscoveryResult> DiscoverAsync(
        IReadOnlyList<IDeviceFinder> finders, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var infos = await DiscoverAcrossTransportsAsync(finders, timeout, cancellationToken).ConfigureAwait(false);

        // Asked after the finders are disposed, which leaves the report of their last pass alone.
        var busyPorts = finders
            .OfType<IBusyPortReporter>()
            .SelectMany(finder => finder.TakeBusyPortsFromLastPass())
            .Where(port => !IsConnectedHere(port.PortName))
            .Select(UnavailablePort.From)
            .ToList();

        var ids = MintIds(infos);
        var devices = new List<DiscoveredDevice>(infos.Count);
        for (var i = 0; i < infos.Count; i++)
        {
            AddDiscovered(ids[i], infos[i]);
            devices.Add(DiscoveredDevice.From(ids[i], infos[i]));
        }

        return new DiscoveryResult(devices, busyPorts);
    }

    /// <summary>Whether this server itself has the port open, for a device it is connected to.</summary>
    private bool IsConnectedHere(string portName) => _registry.Devices.Any(
        r => r.Device.IsConnected
             && string.Equals(r.DiscoveryInfo?.PortName, portName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The transport finders a discovery pass runs over, in the order their results are reported.
    /// WiFi comes first so that a device reachable both ways keeps the ordering callers have always
    /// seen. When the operator named ports or addresses, nothing else is looked at
    /// (<see cref="ServerOptions.RestrictsDiscovery"/>). Internal for testing.
    /// </summary>
    internal static IReadOnlyList<IDeviceFinder> CreateTransportFinders(bool wifi, bool serial, ServerOptions options)
    {
        var finders = new List<IDeviceFinder>(2);
        if (wifi && options.WifiHosts.Count > 0)
        {
            // No interface to broadcast on, so only the named addresses are asked.
            finders.Add(new WifiDeviceFinder { InterfaceProvider = () => [], UnicastTargets = options.WifiHosts });
        }
        else if (wifi && !options.RestrictsDiscovery)
        {
            finders.Add(new WifiDeviceFinder());
        }

        if (serial && options.SerialPorts.Count > 0)
        {
            finders.Add(new SerialDeviceFinder(
                SerialDeviceFinder.DefaultBaudRate,
                usbPortDescriptorProvider: null,
                portNameProvider: () => SelectPorts(
                    SerialStreamTransport.GetAvailablePortNames(), options.SerialPorts)));
        }
        else if (serial && !options.RestrictsDiscovery)
        {
            finders.Add(new SerialDeviceFinder());
        }

        return finders;
    }

    /// <summary>
    /// The attached ports that <paramref name="wanted"/> names. Windows does not tell <c>com5</c>
    /// from <c>COM5</c>; elsewhere a port is a path. Internal for testing.
    /// </summary>
    internal static string[] SelectPorts(IEnumerable<string> attached, IReadOnlyList<string> wanted) =>
        attached
            .Where(port => wanted.Contains(
                port, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
            .ToArray();

    /// <summary>
    /// Runs the supplied transport finders concurrently and returns one deduplicated device set.
    /// Owns the finders: they are disposed before this returns, so the caller passes them in and
    /// forgets them. Internal for testing.
    /// </summary>
    /// <remarks>
    /// The fan-out itself is <see cref="AllTransportsDeviceFinder"/> rather than a local
    /// <c>Task.WhenAll</c> — Core already had the primitive, and with it come two behaviours this
    /// path did not have: intra-transport duplicates collapse (the same unit reported twice by one
    /// finder is one entry, while the same unit reached over two transports stays two, because the
    /// identity is transport-prefixed), and one transport failing no longer sinks the pass. A WiFi
    /// probe on a host with no usable network used to throw straight out of <c>discover_devices</c>
    /// and lose the USB device that was found alongside it.
    /// </remarks>
    internal static async Task<IReadOnlyList<IDeviceInfo>> DiscoverAcrossTransportsAsync(
        IReadOnlyList<IDeviceFinder> finders,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Both transports disabled is a legitimate no-op call, but AllTransportsDeviceFinder
            // requires at least one finder — answer it here rather than let the aggregator throw.
            if (finders.Count == 0)
            {
                return Array.Empty<IDeviceInfo>();
            }

            using var allTransports = new AllTransportsDeviceFinder(finders);
            return await allTransports.DiscoverAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // AllTransportsDeviceFinder only disposes finders it created itself, so the ones
            // constructed above are ours to release — including when the pass throws.
            foreach (var finder in finders)
            {
                finder.Dispose();
            }
        }
    }

    // ------------------------------------------------------------- connection

    /// <summary>
    /// Connects to a discovered device and files it in the registry under its <c>deviceId</c>.
    /// Reconnecting an id that is already live (or connecting a second transport to a device that
    /// is already connected) is not an error: the registry's default duplicate policy hands back
    /// the existing connection, whose id is the one returned — so always use the returned
    /// <c>deviceId</c> for follow-up calls rather than assuming it is the one passed in.
    /// Under <c>--read-only</c> the board is only observed, and a board that does not describe itself
    /// without being taken control of is refused.
    /// </summary>
    public async Task<ConnectedDeviceInfo> ConnectAsync(string deviceId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_discovered.TryGetValue(deviceId, out var info))
            {
                throw new InvalidOperationException(
                    $"Unknown deviceId '{deviceId}'. Call discover_devices first and use a deviceId from its result.");
            }

            // The registry prunes stale handles (device dropped since it was registered) before
            // the duplicate check, so a dropped device reconnects instead of returning a dead one.
            DeviceRegistrationResult result;
            try
            {
                // Connecting normally takes control of the board: it stops a stream or an SD
                // recording, powers the board on and sets the stream format (issue #1237).
                result = await _registry
                    .ConnectAsync(
                        info, deviceId, _options.ReadOnly ? DeviceConnectionOptions.Observing : null, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (_options.ReadOnly
                && ex is (ScpiInitializationErrorException or ChannelPopulationTimeoutException))
            {
                throw ReadOnlyConnectRefused(ex);
            }

            var registration = AcceptConnection(_registry, deviceId, info, result);
            return ConnectedDeviceInfo.From(registration.Key, registration.Device);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The error for a board that a <c>--read-only</c> connect got no description from. Internal for
    /// testing.
    /// </summary>
    /// <remarks>
    /// Firmware 3.10.0 does not describe itself while it streams or records (#1233). Taking control
    /// of the board would get the description, and end the session, so the connect is refused.
    /// </remarks>
    internal static InvalidOperationException ReadOnlyConnectRefused(Exception failure) =>
        new(
            $"{failure.Message} This server runs with --read-only, so it did not stop, power on or "
            + "configure the board to get an answer. If the board is streaming or recording, let that end, "
            + "or stop it in the program that started it, then connect again. A server without --read-only "
            + "can connect now, but it ends the stream or recording.",
            failure);

    /// <summary>
    /// Turns the registry's answer into the connection to report, refusing one that turned out to
    /// be a different unit. Internal for testing.
    /// </summary>
    /// <remarks>
    /// An id names a unit by serial number or MAC address, but a connection is opened to the
    /// <i>address</i> that unit was last seen at, and another unit may have taken it since: a second
    /// device on the same USB port, or a DHCP lease handed on. Returned under the requested id,
    /// every later call would configure and drive the wrong hardware. An id made of a port or an IP
    /// address names that address, so there is nothing to check it against.
    /// </remarks>
    internal static DeviceRegistration AcceptConnection(
        DaqifiDeviceRegistry registry, string deviceId, IDeviceInfo requested, DeviceRegistrationResult result)
    {
        var registration = result.Registration
            ?? throw new InvalidOperationException(
                $"Connection to '{deviceId}' was canceled by the duplicate-device policy.");

        if (FindMismatch(deviceId, requested, registration.Device.Metadata) is { } mismatch)
        {
            // Only a connection this call opened is closed again; one that was already live under
            // its own id belongs to whoever opened it.
            if (result.Outcome != DeviceRegistrationOutcome.DuplicateRejected)
            {
                registry.Remove(registration.Device);
            }

            throw new InvalidOperationException(
                $"The device at {Address(requested) ?? "that address"} is now {mismatch.Actual}, not the "
                + $"{mismatch.Wanted} that '{deviceId}' stands for, so it was not connected under that id. "
                + "Call discover_devices again and connect to the deviceId it reports.");
        }

        return registration;
    }

    /// <summary>
    /// How the connected device contradicts the one that was discovered, or <c>null</c> when nothing
    /// both of them report says it is a different unit.
    /// </summary>
    /// <remarks>
    /// Reads the device's own metadata, not the registration's identity, which fills in whatever
    /// the device left out from the very discovery result being checked. The serial number decides
    /// when both report one, except for an id made of the MAC address: that is what it stands for,
    /// and it is also what tells apart two units reporting the same serial number.
    /// </remarks>
    private static (string Wanted, string Actual)? FindMismatch(
        string deviceId, IDeviceInfo requested, DeviceMetadata connected)
    {
        var wantedMac = KnownMacAddress(requested.MacAddress);
        var namedByMac = wantedMac is not null && deviceId == MintId(requested.ConnectionType, wantedMac);

        if (KnownSerialNumber(requested.SerialNumber) is { } wanted
            && KnownSerialNumber(connected.SerialNumber) is { } actual)
        {
            if (!DeviceIdentity.Create(wanted).Matches(DeviceIdentity.Create(actual)))
            {
                return ($"serial number {wanted}", $"serial number {actual}");
            }

            if (!namedByMac)
            {
                return null;
            }
        }

        return wantedMac is not null
            && KnownMacAddress(connected.MacAddress) is { } actualMac
            && !DeviceIdentity.Create(null, wantedMac).Matches(DeviceIdentity.Create(null, actualMac))
                ? ($"MAC address {wantedMac}", $"MAC address {actualMac}")
                : null;
    }

    public async Task<DisconnectResult> DisconnectAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopCaptureOnAsync(deviceId).ConfigureAwait(false);
            var device = _registry.Devices
                .Where(r => r.Key == deviceId && r.Device.IsConnected)
                .Select(r => r.Device)
                .FirstOrDefault();
            var notes = new List<string>();
            if (device is ISdCardOperations { IsLoggingToSdCard: true })
            {
                notes.Add("An SD log was running, and the board goes on recording. The next connect, from this "
                    + "server or from a DAQiFi app, ends the log.");
            }

            if (device is not null && OutputsInUse(device) is { Count: > 0 } outputs)
            {
                notes.Add($"No output was switched off, so the board can go on driving {string.Join(", ", outputs)}. "
                    + "Tell the user. To change that, connect again.");
            }

            // Remove owns the teardown: disconnect then dispose.
            return new DisconnectResult(
                deviceId,
                WasConnected: _registry.Remove(deviceId),
                notes.Count > 0 ? string.Join(" ", notes) : null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The outputs that the board drives as far as this server knows, by their column names. Read before
    /// the disconnect: Core forgets the PWM state with the connection.
    /// </summary>
    private static List<string> OutputsInUse(DaqifiStreamingDevice device) =>
    [
        .. Snapshot(device).OfType<IDigitalChannel>()
            .Where(c => c.Mode != DigitalPinMode.Input)
            .OrderBy(c => c.ChannelNumber)
            .Select(c => $"DIO{c.ChannelNumber}{(c.Mode == DigitalPinMode.Pwm ? " (PWM)" : "")}"),
        .. AnalogOutputs(device).Where(c => c.OutputVoltage is not null).Select(c => $"analog output {c.ChannelNumber}"),
    ];

    public ConnectedDevices ListConnected() =>
        new(_registry.Devices.Select(r => ConnectedDeviceInfo.From(r.Key, r.Device)).ToList());

    // ----------------------------------------------------------- introspection

    public DeviceStatus GetStatus(string deviceId) => DeviceStatus.From(deviceId, RequireConnected(deviceId));

    public ChannelListing ListChannels(string deviceId) =>
        new(deviceId, Snapshot(RequireConnected(deviceId)).Select(ChannelInfo.From).ToList());

    // ----------------------------------------------------------- configuration

    /// <summary>
    /// Enables exactly the requested analog input channels (by channel number) and disables the
    /// rest. Configuration is applied through <see cref="IStreamingDevice.EnableChannels"/> /
    /// <see cref="IStreamingDevice.DisableChannel"/>, which recompute the device ADC enable bitmask.
    /// </summary>
    public async Task<ConfigureResult> ConfigureAnalogChannelsAsync(
        string deviceId, int[] enabledChannels, CancellationToken cancellationToken = default)
    {
        RequireControl();
        var device = Require(deviceId);

        return await device.RunExclusiveAsync(async ct =>
        {
            // The last point a cancel is honored. Once the mask below goes out, the capability
            // re-read and the rate check after it have to land with it, or a widened channel set
            // is left live under a rate the firmware will not stream at. The re-read is a bounded
            // text exchange, so it is not handed the token: cancelling it part-way would skip the
            // rate check and abandon the exchange with the device's reply still arriving.
            ct.ThrowIfCancellationRequested();

            var analog = Snapshot(device).Where(c => c.Type == ChannelType.Analog).ToList();
            var validNumbers = analog.Select(c => c.ChannelNumber).ToHashSet();

            var wanted = new HashSet<int>(enabledChannels ?? Array.Empty<int>());
            var unknown = wanted.Where(n => !validNumbers.Contains(n)).OrderBy(n => n).ToList();
            if (unknown.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Unknown analog channel(s): {string.Join(", ", unknown)}. " +
                    $"This device has analog channels: {string.Join(", ", validNumbers.OrderBy(n => n))}.");
            }

            var toEnable = analog.Where(c => wanted.Contains(c.ChannelNumber)).ToList();
            foreach (var ch in analog.Where(c => !wanted.Contains(c.ChannelNumber) && c.IsEnabled))
            {
                device.DisableChannel(ch);
            }
            if (toEnable.Count > 0)
            {
                device.EnableChannels(toEnable);
            }

            // The device's authoritative rate cap (CapabilityStreaming.CurrentMaximumSampleRateHz) is
            // scoped to the channel set enabled when the document was read — refresh it now so
            // set_sample_rate validates against the configuration that is actually live.
            await RefreshCapabilityDocumentAsync(device).ConfigureAwait(false);

            var adjustedFromHz = EnforceSampleRateCap(device);

            return new ConfigureResult(
                deviceId, EnabledAnalog(device), device.SampleRateHz, ComputeSampleRateCapHz(device), adjustedFromHz);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Says what is wired to an analog input: its name, and the conversion from volts to the unit it
    /// measures. Sent to no device; it lives as long as the connection does.
    /// </summary>
    /// <remarks>
    /// Waits for a running capture to end, so the values under one column all have one unit.
    /// </remarks>
    public async Task<ChannelInfo> LabelAnalogChannelAsync(
        string deviceId,
        int channel,
        string? name,
        string? unit,
        double gain,
        double offset,
        CancellationToken cancellationToken = default)
    {
        var device = Require(deviceId);
        var scaling = new ChannelScaling(gain, offset, unit);

        // Both end up in one line of text somewhere: a listing, or the header of a CSV.
        if ($"{name}{unit}".Any(char.IsControl))
        {
            throw new InvalidOperationException("A name or unit cannot have line breaks or other control characters.");
        }

        // Without a unit the converted numbers would still be reported as volts.
        if (scaling.Unit is null && !scaling.IsIdentity)
        {
            throw new InvalidOperationException(
                "A gain or offset needs a unit: the converted values are not volts any more. Pass unit, for example \"A\".");
        }

        return await device.RunExclusiveAsync(ct =>
        {
            ct.ThrowIfCancellationRequested();

            var analog = Snapshot(device).OfType<AnalogChannel>().ToList();
            var target = analog.FirstOrDefault(c => c.ChannelNumber == channel)
                ?? throw new InvalidOperationException(
                    $"Unknown analog channel: {channel}. This device has analog channels: "
                    + $"{string.Join(", ", analog.Select(c => c.ChannelNumber).Order())}.");

            target.Name = string.IsNullOrWhiteSpace(name) ? target.PhysicalName : name.Trim();
            target.Scaling = scaling.Unit is null ? scaling.WithUnit(SampleValueUnits.Volts) : scaling;
            return Task.FromResult(ChannelInfo.From(target));
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Enables exactly the requested digital channels (by channel number) and disables the rest.
    /// The wire-level DIO enable is global — enabling any digital channel turns the whole port
    /// on — but per-channel enablement determines which channels the streaming decode samples.
    /// </summary>
    public async Task<ConfigureDigitalResult> ConfigureDigitalChannelsAsync(
        string deviceId, int[] enabledChannels, CancellationToken cancellationToken = default)
    {
        RequireControl();
        var device = Require(deviceId);

        return await device.RunExclusiveAsync(ct =>
        {
            ct.ThrowIfCancellationRequested();

            var digital = Snapshot(device).Where(c => c.Type == ChannelType.Digital).ToList();
            var validNumbers = digital.Select(c => c.ChannelNumber).ToHashSet();

            var wanted = new HashSet<int>(enabledChannels ?? Array.Empty<int>());
            var unknown = wanted.Where(n => !validNumbers.Contains(n)).OrderBy(n => n).ToList();
            if (unknown.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Unknown digital channel(s): {string.Join(", ", unknown)}. " +
                    $"This device has digital channels: {string.Join(", ", validNumbers.OrderBy(n => n))}.");
            }

            var toEnable = digital.Where(c => wanted.Contains(c.ChannelNumber)).ToList();
            foreach (var ch in digital.Where(c => !wanted.Contains(c.ChannelNumber) && c.IsEnabled))
            {
                device.DisableChannel(ch);
            }
            if (toEnable.Count > 0)
            {
                device.EnableChannels(toEnable);
            }

            return Task.FromResult(new ConfigureDigitalResult(
                deviceId,
                EnabledDigital(device),
                device.SampleRateHz));
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets a digital channel's direction (input or output) via
    /// <see cref="IStreamingDevice.SetDioDirection"/>.
    /// </summary>
    public async Task<DigitalPinResult> SetDigitalDirectionAsync(
        string deviceId, int channel, WireDigitalDirection direction, CancellationToken cancellationToken = default)
    {
        var wanted = direction.ToCore();

        RequireControl();
        var device = Require(deviceId);
        var ch = RequireDigitalChannel(device, channel);

        // The PWM check runs inside the same exclusive section as the write it guards, so no
        // concurrent tool call can toggle PWM between the check and the send (#449) — an outer,
        // unlocked check would leave that race open and could let Core's SDK-oriented exception
        // (naming SetPwmEnabled, not an MCP tool) leak through instead of this guard's message.
        return await device.RunExclusiveAsync(ct =>
        {
            ct.ThrowIfCancellationRequested();
            RequirePwmDisabled(ch);
            device.SetDioDirection(ch, wanted);

            return Task.FromResult(DigitalPinResult.From(deviceId, ch));
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Drives a digital output channel high or low. A channel still in input direction is
    /// switched to output first, so a single call is enough to drive a pin.
    /// </summary>
    public async Task<DigitalPinResult> SetDigitalOutputAsync(
        string deviceId, int channel, bool high, CancellationToken cancellationToken = default)
    {
        RequireControl();
        var device = Require(deviceId);
        var ch = RequireDigitalChannel(device, channel);

        // Value-then-direction is the sequence that must not be split: another tool call landing
        // between them could change the value before the pin drives it. The PWM check runs inside the same exclusive section for the same reason — see SetDigitalDirectionAsync.
        return await device.RunExclusiveAsync(ct =>
        {
            ct.ThrowIfCancellationRequested();
            RequirePwmDisabled(ch);
            DriveDigitalOutput(device, ch, high);

            return Task.FromResult(DigitalPinResult.From(deviceId, ch));
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Value, then direction — the order every digital write here uses. The firmware stores a value
    /// for a pin that is an input, and drives the stored value when the pin becomes an output, so the
    /// other order would first drive the level the pin had before. Call it inside the device's
    /// exclusive section, after <see cref="RequirePwmDisabled"/>.
    /// </summary>
    private static void DriveDigitalOutput(IStreamingDevice streaming, IDigitalChannel channel, bool high)
    {
        streaming.SetDioValue(channel, high);

        if (channel.Direction != ChannelDirection.Output)
        {
            streaming.SetDioDirection(channel, ChannelDirection.Output);
        }
    }

    /// <summary>
    /// Configures and starts PWM output on a PWM-capable digital channel: duty first, then the
    /// shared frequency when supplied, then enable. The device's PWM frequency is global (one
    /// hardware timer drives all PWM channels).
    /// </summary>
    public async Task<PwmResult> SetPwmOutputAsync(
        string deviceId, int channel, int dutyCyclePercent, int frequencyHz, CancellationToken cancellationToken = default)
    {
        RequireControl();
        var device = Require(deviceId);
        var ch = RequireDigitalChannel(device, channel);

        return await device.RunExclusiveAsync(ct =>
        {
            ct.ThrowIfCancellationRequested();

            // Duty before frequency before enable: the firmware applies a stored duty when the
            // frequency is (re)programmed, so this order never leaves a stale compare value.
            // Core.PwmFrequencyHz always holds a commandable value (a session default when
            // nothing has been set yet), so a caller-supplied frequencyHz of 0 just means "use
            // that value" rather than requiring special-casing here.
            var desiredFrequencyHz = frequencyHz != 0 ? frequencyHz : device.PwmFrequencyHz;

            // The frequency is checked before the duty goes out. Core checks it too, but only in
            // SetPwmFrequency below: by then a running output has already moved to the new duty, and
            // the caller is told that the call was refused.
            var floorHz = device.PwmFrequencyFloorHz;
            if (desiredFrequencyHz < floorHz || desiredFrequencyHz > DaqifiStreamingDevice.MaximumPwmFrequencyHz)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(frequencyHz), desiredFrequencyHz,
                    $"PWM frequency must be {floorHz}-{DaqifiStreamingDevice.MaximumPwmFrequencyHz} Hz.");
            }

            try
            {
                device.SetPwmDutyCycle(ch, dutyCyclePercent);
            }
            catch (ArgumentOutOfRangeException ex) when (ex.ParamName == nameof(dutyCyclePercent))
            {
                // Core's message names SetPwmEnabled(channel, false), an SDK method an MCP caller
                // cannot invoke, so name disable_pwm_output instead (the goal RequirePwmDisabled serves
                // for direction/output) and keep Core's exception as the inner, as the SD-card
                // Rewrite does. The filter keys on Core's parameter name, so any other
                // out-of-range failure passes through with its own message.
                throw new InvalidOperationException(
                    "Duty cycle must be 1-100 percent. To stop the output, call disable_pwm_output.",
                    ex);
            }

            _pwmDutyCommanded.AddOrUpdate(ch, PwmCommandedMarker);

            // Reprogram the shared device-wide timer. Core skips the SCPI round-trip when the
            // frequency is unchanged from what it last sent this connection (#345), so a duty-only
            // update or re-enable no longer costs an extra round-trip and needs no agent-side cache.
            device.SetPwmFrequency(desiredFrequencyHz);
            _pwmFrequencyCommanded.AddOrUpdate(device, PwmCommandedMarker);

            device.SetPwmEnabled(ch, true);

            return Task.FromResult(PwmResult.From(deviceId, device, ch, dutyCommanded: true, frequencyCommanded: true));
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops PWM output on a digital channel. A pin whose direction is output is then driven low: at
    /// once on firmware 3.10.0 and newer, and on older firmware at the next write to it or the next
    /// streaming tick, high-impedance until then. Deliberately sent
    /// for every digital channel, including one that is not <see cref="IDigitalChannel.IsPwmCapable"/>:
    /// that is Core's only recovery command for a channel the firmware flagged PWM-active before
    /// failing its capability check (e.g. via a raw command outside Core's guard), so skipping the
    /// send here would remove the one MCP-level way to clear that wedge. On a channel that was never
    /// actually armed the firmware rejects the command, but that send is fire-and-forget — Core does
    /// not read the device's error queue back, so this call still succeeds and neither throws nor
    /// reports the rejection in its <see cref="PwmResult"/> (#450).
    /// </summary>
    public async Task<PwmResult> DisablePwmOutputAsync(
        string deviceId, int channel, CancellationToken cancellationToken = default)
    {
        RequireControl();
        var device = Require(deviceId);
        var ch = RequireDigitalChannel(device, channel);

        return await device.RunExclusiveAsync(ct =>
        {
            ct.ThrowIfCancellationRequested();

            device.SetPwmEnabled(ch, false);

            var dutyCommanded = _pwmDutyCommanded.TryGetValue(ch, out var dutyMarker);
            var frequencyCommanded = _pwmFrequencyCommanded.TryGetValue(device, out var frequencyMarker);
            return Task.FromResult(PwmResult.From(deviceId, device, ch, dutyCommanded, frequencyCommanded));
        }, cancellationToken).ConfigureAwait(false);
    }

    // ----------------------------------------------------------- analog output

    /// <summary>
    /// Lists the device's analog-output (DAC) channels with their range, resolution, and the value
    /// each is driving. Read-only: available even under <c>--read-only</c>, and it touches no wire.
    /// </summary>
    /// <remarks>
    /// Empty on every board without DACs, and on a board with them whose capability document did
    /// not describe them. Deliberately not an error: an agent asking what a device can drive is
    /// entitled to the answer "nothing", and <see cref="SetAnalogOutputAsync"/> is where an attempt
    /// to drive one anyway is explained.
    /// </remarks>
    public AnalogOutputListing ListAnalogOutputs(string deviceId) =>
        new(deviceId, AnalogOutputs(RequireConnected(deviceId)).Select(AnalogOutputState.From).ToList());

    /// <summary>
    /// Writes a voltage to an analog-output (DAC) channel: staged, then latched immediately unless
    /// <paramref name="latch"/> is false.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A staged value is held in this process: the device drives the pin as soon as it gets a
    /// voltage, so it is sent only with the latch.
    /// </para>
    /// <para>
    /// A voltage outside the channel's stated range is refused here, before anything reaches the
    /// wire (Core's check, on the channel the device described), and so is a channel the device did
    /// not describe: there is nothing to check it against, and nothing would report back.
    /// </para>
    /// </remarks>
    public async Task<AnalogOutputResult> SetAnalogOutputAsync(
        string deviceId, int channel, double volts, bool latch, CancellationToken cancellationToken = default)
    {
        RequireControl();
        var device = RequireAnalogOutput(deviceId);

        return await device.RunExclusiveAsync(ct =>
        {
            ct.ThrowIfCancellationRequested();

            // Checked inside the exclusive section, with the write it guards: a capability re-read
            // runs under this same lock and rebuilds the analog-output channels, so an outer check
            // could vouch for a channel that no longer exists by the time the value is staged —
            // the shape of #449.
            var output = RequireAnalogOutputChannel(device, deviceId, channel);

            if (latch)
            {
                device.SetAnalogOutput(output, volts);
            }
            else
            {
                device.StageAnalogOutput(output, volts);
            }

            return Task.FromResult(new AnalogOutputResult(
                deviceId,
                channel,
                volts,
                Applied: latch,
                Output: AnalogOutputState.From(output)));
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Applies every analog-output voltage staged since the last latch. The channels change one
    /// after the other, not at the same instant.
    /// </summary>
    /// <remarks>
    /// Latching with nothing staged is harmless — the device re-applies what it already holds — so
    /// this is not refused when no value is pending; a caller that has lost track of what it staged
    /// can always land the device in a known state.
    /// </remarks>
    public async Task<AnalogOutputLatchResult> LatchAnalogOutputsAsync(
        string deviceId, CancellationToken cancellationToken = default)
    {
        RequireControl();
        var device = RequireAnalogOutput(deviceId);

        return await device.RunExclusiveAsync(ct =>
        {
            ct.ThrowIfCancellationRequested();

            device.LatchAnalogOutputs();

            return Task.FromResult(new AnalogOutputLatchResult(
                deviceId,
                AnalogOutputs(device).Select(AnalogOutputState.From).ToList()));
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks the device what voltage an analog output is holding. Read-only: it changes nothing on
    /// the device, so it stays available under <c>--read-only</c>.
    /// </summary>
    /// <remarks>
    /// Refused while the device is streaming. This is a text-mode exchange, and pausing Core's
    /// protobuf reader does not stop the firmware: its binary frames land on the front of the reply,
    /// so the readback would fail as "not a voltage" — a parse error that describes the collision
    /// rather than naming it.
    /// </remarks>
    public async Task<AnalogOutputReading> GetAnalogOutputAsync(
        string deviceId, int channel, CancellationToken cancellationToken)
    {
        var device = RequireAnalogOutput(deviceId);

        return await device.RunExclusiveAsync(async ct =>
        {
            var output = RequireAnalogOutputChannel(device, deviceId, channel);

            if (device.IsStreaming)
            {
                throw new InvalidOperationException(
                    $"Device '{deviceId}' is streaming, and the analog-output readback is a text-mode query "
                    + "whose reply the device's binary stream would corrupt. Stop the stream (or the SD "
                    + "log) and read again; list_analog_outputs reports the last value this server wrote "
                    + "without touching the device.");
            }

            var volts = await device.GetAnalogOutputAsync(output, ct).ConfigureAwait(false);
            return new AnalogOutputReading(deviceId, channel, volts);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SampleRateResult> SetSampleRateAsync(
        string deviceId, int sampleRateHz, CancellationToken cancellationToken = default)
    {
        if (sampleRateHz < 1)
        {
            throw new InvalidOperationException("sampleRateHz must be >= 1.");
        }

        RequireControl();
        var device = Require(deviceId);

        return await device.RunExclusiveAsync(ct =>
        {
            ct.ThrowIfCancellationRequested();

            // The rate goes out with the next start, so one stored now would be reported as the
            // rate of a recording that goes on at the old one (#1259).
            if (device.IsStreaming || ((ISdCardOperations)device).IsLoggingToSdCard)
            {
                throw new InvalidOperationException(
                    "The sample rate cannot be changed while the device is streaming or logging to the SD card: "
                    + "the running session keeps the rate it was started at. Call stop_sd_logging first, set the "
                    + "rate, then start again.");
            }

            var cap = ComputeSampleRateCapHz(device);

            // A cap of 0 is a real answer ("no channels enabled right now"), not a parsing gap —
            // see Daqifi.Core's SampleRateCap. Called out with its own
            // message rather than falling into the generic "exceeds the maximum" rejection below:
            // that message reads as "you asked for too much", which points an agent at lowering
            // sampleRateHz when the actual remedy is enabling a channel first.
            if (cap <= 0)
            {
                throw new InvalidOperationException(
                    "No analog input channels are enabled, so the device has no sample-rate capacity right now. " +
                    "Enable at least one analog channel with configure_analog_channels before setting a " +
                    "sample rate; digital channels are sampled on the analog tick and add no capacity of their own.");
            }

            if (sampleRateHz > cap)
            {
                throw new InvalidOperationException(
                    $"Requested {sampleRateHz} Hz exceeds the maximum {cap} Hz for the currently enabled channels.");
            }

            device.SampleRateHz = sampleRateHz;
            return Task.FromResult(new SampleRateResult(deviceId, sampleRateHz));
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Computes the effective sample-rate ceiling for <paramref name="streaming"/> right now: the
    /// device's own cap for its currently enabled channels
    /// (<see cref="IStreamingDevice.CurrentMaximumSampleRateHz"/>, kept current by
    /// <see cref="RefreshCapabilityDocumentAsync"/> after analog channel configuration),
    /// lowered further by <c>--max-sample-rate-hz</c> if one was configured. Shared by
    /// <see cref="SetSampleRateAsync"/> (to validate a request) and
    /// <see cref="ConfigureAnalogChannelsAsync"/> (to re-validate the rate that is already live
    /// once the analog channel set — and therefore the cap — changes underneath it).
    /// </summary>
    /// <remarks>
    /// The device half of this arithmetic lives in Core (<see cref="SampleRateCap"/>) so every
    /// consumer of the library gets it, not only this server (#481). What stays here is the one
    /// part that is genuinely the server's: its own operator-configured clamp. Zero is a real
    /// answer (no channels enabled) and passes through unfloored.
    /// </remarks>
    private int ComputeSampleRateCapHz(IStreamingDevice streaming) =>
        ApplyServerRateClamp(streaming.CurrentMaximumSampleRateHz, _options.MaxSampleRateHz);

    /// <summary>
    /// Lowers a device's own cap to the operator's <c>--max-sample-rate-hz</c> when one is
    /// configured and is the stricter of the two. The whole of what this server still decides
    /// about sample rate; everything else is Core's (#481).
    /// </summary>
    /// <param name="deviceCapHz">The device's cap, from <see cref="IStreamingDevice.CurrentMaximumSampleRateHz"/>.</param>
    /// <param name="maxSampleRateHzOption">The server's <c>--max-sample-rate-hz</c>, or <c>null</c>.</param>
    /// <returns>The effective cap in Hz.</returns>
    internal static int ApplyServerRateClamp(int deviceCapHz, int? maxSampleRateHzOption) =>
        maxSampleRateHzOption.HasValue ? Math.Min(maxSampleRateHzOption.Value, deviceCapHz) : deviceCapHz;

    /// <summary>
    /// Re-validates the already-live <see cref="IStreamingDevice.SampleRateHz"/> against the
    /// cap this device's channel set now allows, lowering it when the analog set just enabled by
    /// <see cref="ConfigureAnalogChannelsAsync"/> shrank the cap below the rate a previous
    /// <see cref="SetSampleRateAsync"/> call left running
    /// (#447) — otherwise that stale rate stays live, is echoed back to the agent as if it were
    /// still valid, and is unreachable through <see cref="SetSampleRateAsync"/>'s own guard, since
    /// re-requesting the same value now fails.
    /// </summary>
    /// <remarks>
    /// A cap of zero (nothing enabled) leaves the rate alone rather than driving it to zero — zero
    /// is not a meaningful streaming frequency, and the channel set is expected to change again
    /// before streaming actually starts.
    /// </remarks>
    /// <returns>
    /// The rate that was live before the adjustment, or <c>null</c> when no adjustment was needed.
    /// </returns>
    private int? EnforceSampleRateCap(IStreamingDevice streaming)
    {
        var cap = ComputeSampleRateCapHz(streaming);
        var (newRateHz, adjustedFromHz) = SampleRateCap.Enforce(streaming.SampleRateHz, cap);
        if (adjustedFromHz.HasValue)
        {
            streaming.SampleRateHz = newRateHz;
        }

        return adjustedFromHz;
    }

    // --------------------------------------------------------- SD card logging

    public async Task<StartLoggingResult> StartLoggingAsync(
        string deviceId, string? fileName, WireSdLogFormat format, CancellationToken cancellationToken)
    {
        var fmt = format.ToCore();

        RequireControl();
        var device = Require(deviceId);
        ISdCardOperations sd = device;

        // Before the card is listed for a free name. Over WiFi, old firmware refuses the listing, and
        // the reason would then name a newer firmware, which cannot start a log over WiFi either.
        if (!device.IsUsbConnection)
        {
            throw new SdCardRequiresUsbException(
                "Recording to the SD card can only be started over USB, whatever the firmware. Connect "
                + "the board with a USB cable, call discover_devices, and connect to its 'serial:' "
                + "deviceId. Over WiFi, start_capture records to a file on this computer instead.");
        }

        return await device.RunExclusiveAsync(async ct =>
        {
            // Use-time backstop for #447: set_sample_rate refuses an over-cap rate and
            // EnforceSampleRateCap lowers one when configure_analog_channels moves the cap, but
            // re-check here too, since this is the point an out-of-range rate would actually
            // reach the firmware. The firmware's response to an over-cap rate is a silent one —
            // it refuses with "Data out of range" and streams zero samples, with no exception and
            // no ErrorOccurred — so failing loudly here is the only way an agent finds out before
            // a logging session comes back empty.
            var cap = ComputeSampleRateCapHz(device);
            if (cap > 0 && device.SampleRateHz > cap)
            {
                throw new InvalidOperationException(
                    $"The current sample rate ({device.SampleRateHz} Hz) exceeds the " +
                    $"maximum {cap} Hz for the currently enabled channels. Call set_sample_rate " +
                    "with a value at or below the maximum before starting SD-card logging.");
            }

            SdCardRecording session;
            try
            {
                var logName = await FindFreeLogNameAsync(device, fileName, fmt, ct).ConfigureAwait(false);

                // The file this server knew by that name is gone from the card. A start that is
                // refused before this, because a log is running, leaves what is known about it.
                _recordedChannels.TryRemove(RecordingKey(device, deviceId, logName), out _);
                _recordedChannels.TryRemove(LaterFilesKey(device, deviceId, logName), out _);
                ForgetLogsNamedAsPartsOf(device, deviceId, logName);

                session = await sd.StartSdCardLoggingAsync(logName, fmt, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (Rewrite(ex, deviceId) is { } rewritten)
            {
                throw rewritten;
            }

            _recordedChannels[RecordingKey(device, deviceId, session.FileName)] = session.AnalogChannelNumbers;
            _recordedChannels[LaterFilesKey(device, deviceId, session.FileName)] = session.AnalogChannelNumbers;

            return new StartLoggingResult(
                deviceId, session.FileName, session.Format.ToWire(), device.SampleRateHz, EnabledAnalog(device),
                "The log ends when stop_sd_logging is called, or when this server closes, for example because "
                + "the user quits the assistant app. Tell the user.");
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The name to start a log with, so that the log replaces no file on the card. Firmware before
    /// 3.10.0 empties a file of that name when the log starts, and says nothing.
    /// </summary>
    /// <remarks>
    /// The folder does not count: the device picks a bucket folder itself. A card that cannot be
    /// listed fails the start too, because then nobody knows.
    /// </remarks>
    /// <param name="device">The device.</param>
    /// <param name="fileName">The name the caller asked for, or none for the date and time.</param>
    /// <param name="format">The format of the log.</param>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <exception cref="InvalidOperationException">
    /// The log would replace a file under the name the caller asked for, or the board would shorten the name.
    /// </exception>
    private static async Task<string> FindFreeLogNameAsync(
        DaqifiStreamingDevice device, string? fileName, SdCardLogFormat format, CancellationToken cancellationToken)
    {
        // The file system of the board drops these, so the log would have another name than this one.
        if (!string.IsNullOrWhiteSpace(fileName)
            && (fileName[^1] is '.' or ' ' or '/' or '\\' || fileName.Any(char.IsControl)))
        {
            throw new InvalidOperationException(
                "A fileName cannot end with a dot, a space or a slash, or have a control character in it: the "
                + "board drops those, and the log could replace another file. The log was not started. "
                + "Use another fileName.");
        }

        var files = await ((ISdCardOperations)device).GetSdCardFilesAsync(cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(fileName))
        {
            return FindFileALogWouldReplace(files, fileName) is not { } file
                ? fileName
                : throw new InvalidOperationException(
                    $"'{file.RelativePath}' is already on the SD card, and a log with the name '{fileName}' "
                    + "would replace it, at the start or when the log gets too large for one file. The log was "
                    + "not started. Use another fileName, or none to get a name with the date and time. "
                    + "To use this name again, save the file with download_sd_file, then call delete_sd_file.");
        }

        // The same local time comes twice when summer time ends, and a card can come from another board.
        var time = device.Clock.GetLocalNow().DateTime;
        while (true)
        {
            var name = SdCardOperations.GenerateLogFileName(time, format);
            if (FindFileALogWouldReplace(files, name) is null)
            {
                return name;
            }

            time = time.AddSeconds(1);
        }
    }

    /// <summary>
    /// The first of <paramref name="files"/> that a log called <paramref name="logName"/> would replace:
    /// a file of that name, or of one that the log goes on in when it gets too large, which is
    /// <c>test-1.bin</c> to <c>test-9999.bin</c> for <c>test.bin</c>.
    /// </summary>
    private static SdCardFileInfo? FindFileALogWouldReplace(IEnumerable<SdCardFileInfo> files, string logName)
    {
        var name = NameWithoutFolder(logName);
        return files.FirstOrDefault(f =>
            string.Equals(f.FileName, name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(LogOfPart(f.FileName), name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The first file of the log that <paramref name="fileName"/> would be a later file of, as
    /// <c>test.bin</c> for <c>test-1.bin</c> to <c>test-9999.bin</c>, or <c>null</c> for another name.
    /// </summary>
    /// <param name="fileName">A file name without a folder.</param>
    private static string? LogOfPart(string fileName)
    {
        var extension = Path.GetExtension(fileName);
        var stem = fileName[..^extension.Length];
        var dash = stem.LastIndexOf('-');
        return dash > 0
            && stem[(dash + 1)..] is { Length: >= 1 and <= 4 } number
            && number[0] != '0'
            && number.All(char.IsAsciiDigit)
                ? stem[..dash] + extension
                : null;
    }

    /// <summary>The device picks a bucket folder for a file itself, so a log is known without one.</summary>
    private static string NameWithoutFolder(string fileName)
    {
        var name = fileName.Trim();
        return name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
    }

    public async Task<StopLoggingResult> StopLoggingAsync(string deviceId, CancellationToken cancellationToken)
    {
        RequireControl();
        var device = Require(deviceId);
        ISdCardOperations sd = device;

        return await device.RunExclusiveAsync(async ct =>
        {
            var wasLogging = sd.IsLoggingToSdCard;
            await sd.StopSdCardLoggingAsync(ct).ConfigureAwait(false);
            var note = !wasLogging ? null
                : device.LastSdCardLogWasTakenOver
                    ? "Another program had taken the board before this stop, so the log ended earlier than now. "
                      + "The stream of that program was not stopped. Tell the user."
                : device.LastSdCardLogEndedEarly
                    ? "The board had stopped recording to the SD card before this stop, so the log is shorter than "
                      + "expected. The usual cause is a card that failed or was taken out. Tell the user."
                : null;
            if (wasLogging && !device.LastSdCardLogWasTakenOver
                && await DescribeSdLossAsync(device, ct).ConfigureAwait(false) is { } loss)
            {
                note = note is null ? loss : $"{note} {loss}";
            }

            return new StopLoggingResult(deviceId, sd.IsLoggingToSdCard, note);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// What the log that was just stopped has lost on its way to the card, or <c>null</c> when the board
    /// counted no loss or does not say.
    /// </summary>
    private static async Task<string?> DescribeSdLossAsync(DaqifiStreamingDevice device, CancellationToken cancellationToken)
    {
        StreamStats stats;
        try
        {
            // The board answers nothing until it has closed the file, which can take seconds. This
            // question allows for that time, and the one for the counters does not.
            await device.GetStreamOwnerAsync(cancellationToken).ConfigureAwait(false);
            stats = await device.GetStreamStatsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return null; // The log has been stopped, and only this remark is missing.
        }

        return stats.SdDroppedBytes is not > 0 ? null
            : $"The board could not write {stats.SdDroppedBytes}"
              + (stats.TotalBytesStreamed is { } total ? $" of {total}" : string.Empty)
              + " bytes of this log to the SD card, so the recording has gaps and can be split into several files. Tell the user.";
    }

    // ------------------------------------------------------------ SD card retrieval

    /// <summary>
    /// Lists the files on the device's SD card. Available under <c>--read-only</c> on a board that is
    /// neither streaming nor recording: see <see cref="RequireNoSessionToEndAsync"/>.
    /// </summary>
    public async Task<SdFileListing> ListSdFilesAsync(string deviceId, CancellationToken cancellationToken)
    {
        var device = Require(deviceId);
        ISdCardOperations sd = device;

        await RequireNoSessionToEndAsync(device, deviceId, cancellationToken).ConfigureAwait(false);

        IReadOnlyList<SdCardFileInfo> files;
        try
        {
            files = await sd.GetSdCardFilesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (Rewrite(ex, deviceId) is { } rewritten)
        {
            throw rewritten;
        }

        var entries = files.Select(SdFileEntry.From).ToList();
        return new SdFileListing(deviceId, entries.Count, entries);
    }

    /// <summary>
    /// Reports free/used/total space on the device's SD card. Available even under
    /// <c>--read-only</c>, under the same condition as <see cref="ListSdFilesAsync"/>.
    /// </summary>
    public async Task<SdStorageReport> GetSdStorageAsync(string deviceId, CancellationToken cancellationToken)
    {
        var device = Require(deviceId);
        ISdCardOperations sd = device;

        await RequireNoSessionToEndAsync(device, deviceId, cancellationToken).ConfigureAwait(false);

        try
        {
            var storage = await sd.GetSdCardStorageAsync(cancellationToken).ConfigureAwait(false);
            return SdStorageReport.From(deviceId, storage);
        }
        catch (Exception ex) when (Rewrite(ex, deviceId) is { } rewritten)
        {
            throw rewritten;
        }
    }

    /// <summary>
    /// Downloads an SD-card file to this machine and, when <paramref name="exportCsv"/> is set,
    /// parses it and writes a CSV alongside it.
    /// </summary>
    /// <remarks>
    /// Available under <c>--read-only</c>, under the same condition as <see cref="ListSdFilesAsync"/>:
    /// it reads device data and changes nothing on the card. It does write two files into this machine's temp directory, which is the only way the agent
    /// can be handed the data at all.
    /// </remarks>
    public async Task<SdDownloadReport> DownloadSdFileAsync(
        string deviceId, string fileName, bool exportCsv, CancellationToken cancellationToken)
    {
        var name = RequireFileName(fileName);
        var device = Require(deviceId);
        ISdCardOperations sd = device;

        // Snapshotted BEFORE the download: the download stops the device's reader and can
        // leave the transport mid-switch on a timeout, so this is the last point the live channel
        // state is guaranteed readable. It carries the calibration and — the part that actually
        // matters — the timestamp clock, which firmware 3.7.2 and earlier do not write into SD
        // logs at all. Without it the parser falls back to a 50 MHz guess against a 42 MHz clock
        // and every reconstructed timestamp comes out ~19% fast.
        var liveConfig = exportCsv ? SdCardDeviceConfiguration.FromDevice(device) : null;

        // Ahead of the listing and again ahead of the transfer: each stops the board, and a listing
        // can take long enough for another program to start something in between.
        await RequireNoSessionToEndAsync(device, deviceId, cancellationToken).ConfigureAwait(false);

        // listingIsAuthoritative: false — a download that cannot be satisfied fails loudly on its
        // own, so an unreadable listing must never be the reason a retrievable file is refused.
        name = await ResolveFileNameAsync(sd, name, listingIsAuthoritative: false, cancellationToken)
            .ConfigureAwait(false);

        await RequireNoSessionToEndAsync(device, deviceId, cancellationToken).ConfigureAwait(false);
        Require(deviceId); // again: start_capture can have taken the device during the listing

        SdCardDownloadResult download;
        try
        {
            download = await sd.DownloadSdCardFileAsync(name, progress: null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (Rewrite(ex, deviceId) is { } rewritten)
        {
            throw rewritten;
        }

        var localPath = download.FilePath
            ?? throw new InvalidOperationException(
                $"The download of '{name}' reported no local file path, so there is nothing to read.");

        string? csvPath = null;
        long? rowCount = null;
        long? sampleCount = null;
        string? csvError = null;

        if (exportCsv)
        {
            try
            {
                (csvPath, rowCount, sampleCount, csvError) =
                    await ExportCsvAsync(
                        localPath, name, liveConfig, device.Name, cancellationToken,
                        RecordedChannelsOf(device, deviceId, name, sd.SdCardFiles)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // The raw file is already on disk and took the whole transfer to get there.
                // Failing the tool call here would hand back an error and no path, and the agent
                // would re-download to discover the same thing.
                csvError = ex.Message;
                _logger.LogWarning(ex, "CSV export failed for '{FileName}'; the raw download at {Path} is unaffected.", name, localPath);
            }
        }

        return new SdDownloadReport(
            deviceId,
            download.FileName,
            download.SizeInBytes,
            Milliseconds(download.Duration),
            localPath,
            csvPath,
            rowCount,
            sampleCount,
            csvError);
    }

    /// <summary>
    /// Deletes a file from the device's SD card. Destructive, so it is refused under
    /// <c>--read-only</c>, and refused outright for a name the card does not list.
    /// </summary>
    /// <remarks>
    /// The firmware accepts a delete for a name that is not on the card without complaint, and the
    /// result record carries nothing that could tell the two apart — so a caller that mistyped a
    /// name used to be told its file was gone while the file was still there. The listing is
    /// consulted first, and a name that is not in it is refused with the names that are, which is
    /// what a caller needs to correct itself.
    /// <para>
    /// Unlike the download, this passes <c>listingIsAuthoritative: true</c>: there is no later step
    /// that would fail loudly, so a listing that cannot be read has to fail the call rather than
    /// wave an unverifiable delete through.
    /// </para>
    /// </remarks>
    public async Task<SdDeleteResult> DeleteSdFileAsync(
        string deviceId, string fileName, CancellationToken cancellationToken)
    {
        RequireControl();
        var name = RequireFileName(fileName);
        var device = Require(deviceId);
        ISdCardOperations sd = device;

        try
        {
            name = await ResolveFileNameAsync(sd, name, listingIsAuthoritative: true, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (Rewrite(ex, deviceId) is { } rewritten)
        {
            throw rewritten;
        }

        Require(deviceId); // again: start_capture can have taken the device during the listing
        try
        {
            await sd.DeleteSdCardFileAsync(name, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (Rewrite(ex, deviceId) is { } rewritten)
        {
            throw rewritten;
        }

        _recordedChannels.TryRemove(RecordingKey(device, deviceId, name), out _);
        return new SdDeleteResult(deviceId, name);
    }

    /// <summary>How long a board has to say whether it is streaming. It reads a flag held in RAM.</summary>
    private static readonly TimeSpan StreamingStateResponseTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Under <c>--read-only</c>, refuses to read the card of a board that is streaming or recording,
    /// or that does not say. Core stops a running stream before it reads the card, and that would end a
    /// session another program started (issue #1237). Sends nothing without <c>--read-only</c>.
    /// </summary>
    /// <remarks>
    /// Core asks the board too, and refuses when another client has it or when the board gives no
    /// readable answer. It goes on when the board streams to this connection, and stops the board
    /// then, which this mode must not do.
    /// </remarks>
    private async Task RequireNoSessionToEndAsync(
        DaqifiStreamingDevice device, string deviceId, CancellationToken cancellationToken)
    {
        if (!_options.ReadOnly)
        {
            return;
        }

        var (isStreaming, reply) = await device
            .QueryStreamingStateAsync(StreamingStateResponseTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (isStreaming == false)
        {
            return;
        }

        // -221 is how firmware 3.10.0 refuses a command because of a running session.
        var isBusy = isStreaming == true || reply?.Contains("-221", StringComparison.Ordinal) == true;
        throw new InvalidOperationException(
            (isBusy
                ? $"Device '{deviceId}' is streaming or recording"
                : $"Device '{deviceId}' did not say whether it is streaming or recording"
                  + (reply is null ? string.Empty : $" (it answered {reply.Trim()})"))
            + ", and reading its SD card would end that. This server runs with --read-only, so the card "
            + "was not read. "
            + (isBusy
                ? "Let the stream or recording end, or stop it in the program that started it, then try again."
                : "Try again."));
    }

    /// <summary>
    /// Confirms the file is actually on the card before a transfer is attempted, and returns the
    /// file's path in the log directory exactly as the card spells it (Core #1174).
    /// </summary>
    /// <remarks>
    /// Asking the firmware for a file that is not there produces no answer at all: the transfer
    /// stalls and gives up 20 seconds later with "the device stopped feeding the transfer", which
    /// tells the caller to retry the one thing that cannot work. A name that does not appear in a
    /// listing is worth failing on immediately, with the names that do.
    /// <para>
    /// Free when the caller listed first — the check runs against the listing Core already cached.
    /// The re-listing on a miss is what keeps it honest: a file recorded since that listing (by
    /// <c>start_sd_logging</c>, say) is genuinely on the card, and must not be rejected for being
    /// absent from a stale snapshot.
    /// </para>
    /// </remarks>
    /// <param name="sd">The card to ask.</param>
    /// <param name="fileName">The name the caller supplied.</param>
    /// <param name="listingIsAuthoritative">
    /// Whether a listing that cannot be read should fail the call. <c>false</c> for the download,
    /// whose own transfer fails loudly, so the check can never be the reason a retrievable file is
    /// refused. <c>true</c> for the delete, where nothing later would notice: the firmware accepts
    /// a delete for an absent name silently, so an unverifiable delete must not proceed.
    /// </param>
    /// <param name="cancellationToken">Cancels the listing refresh.</param>
    internal static async Task<string> ResolveFileNameAsync(
        ISdCardOperations sd, string fileName, bool listingIsAuthoritative, CancellationToken cancellationToken)
    {
        // Core leaves the manifest of a listed recording out of its listing (Core #1235), and in a
        // cached one its recording may be missing only because it was recorded since. So a manifest
        // is looked up in a fresh, full listing.
        var isManifest = SdCardManifest.IsManifestName(fileName);

        // An ambiguous name in the cached listing is checked against a fresh one too: a file
        // deleted since may have made it unique.
        var match = isManifest ? null : Match(sd.SdCardFiles, fileName, out _);
        if (match is not null)
        {
            return match;
        }

        IReadOnlyList<SdCardFileInfo> files;
        try
        {
            files = isManifest
                ? await sd.GetSdCardFilesWithManifestsAsync(cancellationToken).ConfigureAwait(false)
                : await sd.GetSdCardFilesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch when (!listingIsAuthoritative)
        {
            // The listing is a courtesy, not a gate. If it cannot be taken — a busy card, a
            // firmware that will not answer — let the download itself be the thing that fails, so
            // this check can never be the reason a downloadable file is refused.
            return fileName;
        }

        match = Match(files, fileName, out var candidates);
        if (match is not null)
        {
            // Deleting it alone would only take the checksums from a recording that stays.
            if (listingIsAuthoritative && SdCardManifest.FindRecordingOf(match, files)?.RelativePath is { } recording)
            {
                throw new InvalidOperationException(
                    $"'{match}' has the name of the manifest of '{recording}', so it is not deleted on its own. "
                    + $"Delete '{recording}' instead: the manifest goes with the last part of the recording.");
            }

            return match;
        }

        if (candidates.Count > 1)
        {
            throw new InvalidOperationException(
                $"More than one file on the SD card is named '{fileName}'. Pass the path of the one you mean: "
                + string.Join(", ", candidates.Select(f => f.RelativePath)) + ".");
        }

        var available = files.Count == 0
            ? "The card is empty."
            : "On the card: " + string.Join(", ", files.Take(20).Select(f => f.RelativePath))
              + (files.Count > 20 ? $", and {files.Count - 20} more (call list_sd_files for all of them)." : ".");

        throw new InvalidOperationException($"There is no file named '{fileName}' on the SD card. {available}");

        // Matched without case sensitivity because the card's filesystem is not case-sensitive,
        // and what comes back is the card's own spelling of the file's path in the log directory —
        // the firmware is handed what it put in the listing rather than whatever the caller typed.
        // The path is what reaches a file in a bucket folder (Core #1174), so a caller's bare file
        // name is taken only when one entry carries it: two buckets can hold the same name.
        static string? Match(
            IReadOnlyList<SdCardFileInfo> files, string fileName, out IReadOnlyList<SdCardFileInfo> byName)
        {
            byName = Array.Empty<SdCardFileInfo>();

            var byPath = files.FirstOrDefault(
                f => string.Equals(f.RelativePath, fileName, StringComparison.OrdinalIgnoreCase));
            if (byPath is not null)
            {
                return byPath.RelativePath;
            }

            byName = files
                .Where(f => string.Equals(f.FileName, fileName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            // The caller supplied only the leaf. Check the path supplied by the card
            // before using it in a download or delete command too.
            return byName.Count == 1 ? RequireFileName(byName[0].RelativePath) : null;
        }
    }

    /// <summary>
    /// Parses a downloaded log and writes a CSV next to it, returning the CSV path, the two counts
    /// the caller reports (CSV lines and log entries), and a warning when the CSV was written but
    /// is known to be incomplete or its channels are not known.
    /// </summary>
    /// <param name="localPath">The downloaded file.</param>
    /// <param name="deviceFileName">The file's name on the card.</param>
    /// <param name="liveConfig">The connected device's configuration, for what the log leaves out.</param>
    /// <param name="deviceName">The device name to build the column names from.</param>
    /// <param name="cancellationToken">Cancels the export.</param>
    /// <param name="recordedChannels">
    /// The analog channels the log was started with, or <c>null</c> when this server did not start it.
    /// </param>
    internal static async Task<(string CsvPath, long Rows, long Samples, string? Warning)> ExportCsvAsync(
        string localPath,
        string deviceFileName,
        SdCardDeviceConfiguration? liveConfig,
        string? deviceName,
        CancellationToken cancellationToken,
        IReadOnlyList<int>? recordedChannels = null)
    {
        var format = DetectFormat(localPath, deviceFileName);

        var progress = new LastParseProgress();
        var parseOptions = new SdCardParseOptions
        {
            ConfigurationOverride = liveConfig,
            AnalogChannelNumbers = recordedChannels is { Count: > 0 } ? recordedChannels : null,
            Progress = progress,
        };

        var stream = new FileStream(
            localPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: parseOptions.BufferSize, useAsync: true);

        await using (stream.ConfigureAwait(false))
        {
            var session = await SdCardLogFile
                .ParseWithFormatAsync(stream, Path.GetFileName(deviceFileName), format, parseOptions, cancellationToken)
                .ConfigureAwait(false);

            // More values in an entry than channels were recorded: another program has since written
            // a file of this name, so what this server recorded says nothing about it. The parse has
            // seen only the start of the log here; the export below looks at the rest.
            if (parseOptions.AnalogChannelNumbers is { } known && session.ObservedAnalogValueCount > known.Count)
            {
                return await ExportCsvAsync(localPath, deviceFileName, liveConfig, deviceName, cancellationToken)
                    .ConfigureAwait(false);
            }

            // Core's adapter, not a local one: the file's own status message wins and the live
            // device fills in when the log carries none, which is what AsSampleSource does. Zero
            // is the honest last resort — a device with no analog channels exports the digital
            // column alone rather than inventing width.
            var source = session.AsSampleSource(liveConfig, deviceName);

            // Appended, not swapped: the firmware logs in CSV as well as protobuf and JSON, and
            // Core's temp file keeps the device-side extension — so Path.ChangeExtension(".csv")
            // would hand back the path of the file being read for a .csv log and truncate the
            // download on the way to parsing it. A suffix cannot collide with what it is added to.
            var csvPath = localPath + ".csv";

            // The log holds clock ticks and no date. Without a date in its name Core counts from the
            // moment of the parse, and written as absolute times that reads like the recording's own.
            var startIsKnown = session.CreatedDate is not null;

            // Every failure from here on deletes the file it was writing. A caller that is told
            // "no CSV" gets CsvPath=null, so a half-written one left on disk would be litter
            // nobody can name — not even to clean it up. The delete runs after the streams have
            // been disposed by the blocks below, which is what makes it work on Windows too.
            try
            {
                // useAsync, like the input stream above: CsvExporter writes through WriteAsync for
                // every row, and a FileStream opened without it services those on the thread pool
                // instead of the OS async path. See CsvWriteBufferBytes for why the buffer is its
                // own number and not the parse buffer.
                var fileStream = new FileStream(
                    csvPath, FileMode.Create, FileAccess.Write, FileShare.Read,
                    bufferSize: CsvWriteBufferBytes, useAsync: true);
                await using (fileStream.ConfigureAwait(false))
                {
                    var writer = new StreamWriter(fileStream);
                    await using (writer.ConfigureAwait(false))
                    {
                        await new CsvExporter()
                            .ExportAsync(source, writer, new CsvExportOptions { UseRelativeTime = !startIsKnown }, progress: null, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }

                if (source.SampleCount == 0)
                {
                    // A header and nothing else reads like a successful export of a file that had
                    // no data in it. Say so instead, and leave the raw download in place for
                    // whoever wants to look at why.
                    throw new InvalidOperationException(
                        $"'{deviceFileName}' parsed to zero samples, so no CSV was written. The raw file is still available at the returned path.");
                }
            }
            catch
            {
                TryDelete(csvPath);
                throw;
            }

            // The same check as above, for a wider entry that came later in the log.
            if (parseOptions.AnalogChannelNumbers is { } listed && source.WidestAnalogEntry > listed.Count)
            {
                TryDelete(csvPath);
                return await ExportCsvAsync(localPath, deviceFileName, liveConfig, deviceName, cancellationToken)
                    .ConfigureAwait(false);
            }

            // Reported rather than thrown, and the CSV is kept: the columns that did map are real
            // data. Silence is the one unacceptable option — an agent analysing a CSV that quietly
            // lost channels has no way to notice.
            var warning = source.DroppedAnalogColumns > 0
                ? $"The CSV is incomplete: samples in '{deviceFileName}' carry {source.AnalogChannelCount + source.DroppedAnalogColumns} " +
                  $"analog values but only {source.AnalogChannelCount} analog channels are known, so {source.DroppedAnalogColumns} " +
                  "column(s) were dropped."
                : null;

            if (!startIsKnown)
            {
                var undated =
                    $"The start time is not known, because '{deviceFileName}' has no date in its name. "
                    + "The CSV has a 'Relative Time (s)' column, in seconds from its first row, instead of dates and times.";
                warning = warning is null ? undated : $"{warning} {undated}";
            }

            // A reading can name a channel the CSV has no column for, with no change in width,
            // so the dropped-column check above cannot see it (#1122).
            if (source.UnmappedAnalogValueCount > 0)
            {
                var unmapped =
                    $"The CSV is incomplete: {source.UnmappedAnalogValueCount} analog value(s) in '{deviceFileName}' are of a " +
                    "channel the CSV has no column for, and were left out. The raw file at the returned path holds the complete recording.";
                warning = warning is null ? unmapped : $"{warning} {unmapped}";
            }

            // The parser leaves out a row it cannot read and goes on, so the counts above look
            // like those of a whole file.
            if (progress.Last is { RowsSkipped: > 0 } or { TruncatedFinalRow: true })
            {
                var skipped = "The CSV is incomplete:"
                    + (progress.Last.RowsSkipped > 0
                        ? $" {progress.Last.RowsSkipped} row(s) of '{deviceFileName}' could not be read completely."
                        : string.Empty)
                    + (progress.Last.TruncatedFinalRow
                        ? $" The last row at the end of '{deviceFileName}' was cut off and was left out."
                        : string.Empty);
                warning = warning is null ? skipped : $"{warning} {skipped}";
            }

            // Nothing names the channels, so Core took the values as AI0, AI1... by position, for
            // the column names and for the calibration. That can be wrong without looking wrong. Asked
            // of what the export wrote: the values can start after the part the parse looked at.
            if (source.HasUnnamedAnalogValues || (session.AnalogChannelNumbers is null && source.WidestAnalogEntry > 0))
            {
                var unnamed =
                    $"'{deviceFileName}' does not say which analog channels some or all of its values are from, and this "
                    + "server did not record them. The CSV takes those values as AI0, AI1, ... in order, for the column names "
                    + "and for the calibration. They are correct only if the channels enabled for the recording started at AI0 "
                    + "with no gaps.";
                warning = warning is null ? unnamed : $"{warning} {unnamed}";
            }

            return (csvPath, source.RowCount, source.SampleCount, warning);
        }
    }

    /// <summary>
    /// Names one recording: the board, by its serial number when it stated one so that a reconnect
    /// under another id still finds it, and the file on its card.
    /// </summary>
    private static string RecordingKey(DaqifiDevice device, string deviceId, string fileName) =>
        $"{KnownSerialNumber(device.Metadata.SerialNumber) ?? deviceId}\n{NameWithoutFolder(fileName)}";

    /// <summary>
    /// Names the later files of a recording, which the board begins when one gets too large or a write
    /// fails. Apart from <see cref="RecordingKey"/>, because they stay when the first file is deleted.
    /// </summary>
    private static string LaterFilesKey(DaqifiDevice device, string deviceId, string logName) =>
        RecordingKey(device, deviceId, logName) + "\n";

    /// <summary>
    /// Forgets the logs whose names the later files of a new log can get. They are gone from the card, as
    /// the new log can only start then, so a file with such a name is from now on one of the new log.
    /// </summary>
    private void ForgetLogsNamedAsPartsOf(DaqifiDevice device, string deviceId, string logName)
    {
        var board = RecordingKey(device, deviceId, "");
        var log = NameWithoutFolder(logName);
        foreach (var key in _recordedChannels.Keys)
        {
            if (key.StartsWith(board, StringComparison.OrdinalIgnoreCase)
                && string.Equals(LogOfPart(key[board.Length..]), log, StringComparison.OrdinalIgnoreCase))
            {
                _recordedChannels.TryRemove(key, out _);
            }
        }
    }

    /// <summary>
    /// The analog channels of the log that a file belongs to, when this server started it. <c>null</c>
    /// also when the card has that file name in more than one folder, or when a folder was asked for and
    /// no listing shows the file: the server does not know the folder of its log.
    /// </summary>
    private IReadOnlyList<int>? RecordedChannelsOf(
        DaqifiDevice device, string deviceId, string fileName, IReadOnlyList<SdCardFileInfo> listing)
    {
        var name = NameWithoutFolder(fileName);
        var found = listing.Where(f => string.Equals(f.FileName, name, StringComparison.OrdinalIgnoreCase)).ToList();
        var path = fileName.Trim();
        var isListedPath = found is [var only] && string.Equals(only.RelativePath, path, StringComparison.OrdinalIgnoreCase);
        return found.Count > 1 || (name != path && !isListedPath) ? null : LookUpChannels(device, deviceId, name);
    }

    private IReadOnlyList<int>? LookUpChannels(DaqifiDevice device, string deviceId, string fileName) =>
        _recordedChannels.TryGetValue(RecordingKey(device, deviceId, fileName), out var own) ? own
        : LogOfPart(fileName) is { } log
            ? _recordedChannels.GetValueOrDefault(LaterFilesKey(device, deviceId, log))
            : null;

    /// <summary>
    /// Keeps the last parse report, which carries the totals of the file. <see cref="Progress{T}"/>
    /// would deliver it later, on another thread.
    /// </summary>
    private sealed class LastParseProgress : IProgress<SdCardParseProgress>
    {
        public SdCardParseProgress? Last { get; private set; }

        public void Report(SdCardParseProgress value) => Last = value;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort; a leftover temp file is not worth failing over */ }
    }

    /// <summary>
    /// Reads the format of a downloaded log from its first bytes. A log can be started with any name
    /// and any format, and a protobuf log that is read as CSV can give rows nobody recorded. The
    /// device-side name decides only what the bytes leave open.
    /// </summary>
    private static SdCardLogFormat DetectFormat(string localPath, string deviceFileName)
    {
        using var stream = File.OpenRead(localPath);
        var buffer = new byte[4096]; // several JSON records of a board with 16 channels
        var start = buffer.AsSpan(0, stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false));
        if (start.IsEmpty)
        {
            return SdCardLogFile.DetectFormat(deviceFileName);
        }

        var nameIsKnown = SdCardLogFile.TryDetectFormat(deviceFileName, out var named);

        // A text log has no control characters but tabs and line ends. The first message of a protobuf
        // log always has some, in its field tags.
        var isText = true;
        foreach (var value in start[..Math.Min(start.Length, 64)])
        {
            isText &= value >= 0x20 || value is (byte)'\t' or (byte)'\n' or (byte)'\r';
        }

        if (isText)
        {
            var text = Encoding.UTF8.GetString(start).TrimStart();
            if (text.StartsWith('{'))
            {
                return SdCardLogFormat.Json;
            }

            if (text.StartsWith('#'))
            {
                return SdCardLogFormat.Csv;
            }

            // A part of a split log can start in the middle of a record, so its first line says
            // nothing. The complete lines after it do.
            foreach (var line in text.Split('\n').Skip(1).SkipLast(1).Select(l => l.Trim()))
            {
                if (line.StartsWith('{'))
                {
                    return SdCardLogFormat.Json;
                }

                if (line.Contains(',') && line.AsSpan().IndexOfAny("{}[]\":") < 0)
                {
                    return SdCardLogFormat.Csv;
                }
            }

            return nameIsKnown && named == SdCardLogFormat.Json ? SdCardLogFormat.Json : SdCardLogFormat.Csv;
        }

        if (nameIsKnown && named == SdCardLogFormat.Protobuf)
        {
            return named;
        }

        try
        {
            stream.Position = 0;
            DaqifiOutMessage.Parser.ParseDelimitedFrom(stream);
            return SdCardLogFormat.Protobuf;
        }
        catch (InvalidProtocolBufferException ex)
        {
            throw new InvalidOperationException(
                $"The format of '{deviceFileName}' is not known, so no CSV was written: the file does not start with text, " +
                "as a CSV or JSON log does, nor with a protobuf message. The raw file is still available at the returned path.",
                ex);
        }
    }

    /// <summary>
    /// Rewrites the SD-card failures that have an MCP-specific next step into messages naming the
    /// tool to call, and lets everything else through untouched (Core's own messages are already
    /// written for a human). Used as an exception filter, so a null return leaves the original
    /// exception — and its stack — completely unmodified.
    /// </summary>
    private static Exception? Rewrite(Exception ex, string deviceId) => ex switch
    {
        SdCardInUseByOtherClientException => new InvalidOperationException(
            $"Another program is streaming or recording on device '{deviceId}', and an SD card "
            + "operation would end that. Nothing was changed. Let it end, or stop it in the program "
            + "that started it, then try again. Only if the user wants to end it from here, call "
            + "disconnect_device and then connect_device: connecting stops it.", ex),

        // Core's message says what holds the card: an abandoned download needs a reconnect, and
        // stopping a log that is not running would not help it.
        SdCardBusyException busy => new InvalidOperationException(
            $"Device '{deviceId}' is busy with the SD card: {busy.Message} " +
            "If it is still logging, call stop_sd_logging first, then retry.", ex),

        SdCardEmptyTransferException empty => new InvalidOperationException(
            $"{empty.Message} This is also what a live-streaming session does to the SD subsystem: " +
            "run SD retrieval before streaming in the same connection, or start and stop an SD " +
            "recording to re-arm it.", ex),

        FeatureNotSupportedException { Feature: DeviceFeature.SdFileTransferOverWifi } feature =>
            new InvalidOperationException(
                "Over WiFi, the SD card can be used only with firmware newer than 3.10.0, and device "
                + $"'{deviceId}' has {(string.IsNullOrEmpty(feature.ActualVersion) ? "an unknown version" : feature.ActualVersion)}. "
                + "Over USB it works without an update: connect the board with a USB cable, call "
                + "discover_devices, and connect to its 'serial:' deviceId.", ex),

        _ => null,
    };

    /// <summary>
    /// Validates a caller-supplied SD file name and returns it trimmed.
    /// </summary>
    /// <remarks>
    /// The character check mirrors the one Core applies before putting a name into an SCPI command
    /// (quotes, newlines and semicolons), widened to every control character. It has to happen
    /// here, not just in Core: the listing pre-flight runs first and would otherwise answer a name
    /// full of newlines with "there is no file called &lt;several lines of garbage&gt;" instead of
    /// the plain "that is not a valid file name" the caller can act on.
    /// <para>
    /// The firmware opens a bucket file by its forward-slash path relative to the log directory.
    /// Check that format on every host without normalizing the path into a different file.
    /// </para>
    /// </remarks>
    private static string RequireFileName(string? fileName)
    {
        var trimmed = fileName?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new InvalidOperationException(
                "A file name is required. Call list_sd_files to see what is on the card.");
        }

        foreach (var c in trimmed)
        {
            if (char.IsControl(c) || c is '"' or ';')
            {
                throw new InvalidOperationException(
                    "That is not a valid SD file name: quotes, semicolons and control characters "
                    + "(including newlines and tabs) are not allowed. Call list_sd_files and pass a "
                    + "name exactly as it is listed.");
            }
        }

        // Split preserves empty segments, including leading and trailing slashes.
        if (trimmed.Contains('\\') || trimmed.Contains(":/", StringComparison.Ordinal) ||
            trimmed.Split('/').Any(segment => segment.Trim() is "" or "." or ".."))
        {
            throw new InvalidOperationException(
                "That is not a valid SD file name. Pass a relative path from list_sd_files, "
                + "using forward slashes and no drive, empty, '.' or '..' segments.");
        }

        return trimmed;
    }

    // ------------------------------------------------------------------ live data

    /// <summary>
    /// Reads the most recent value on every enabled channel. Waits only as long as it has to: the
    /// read ends as soon as every enabled channel has reported once, and gives up at
    /// <paramref name="timeoutMs"/>.
    /// </summary>
    /// <remarks>
    /// Attaches to the device's live stream, and starts one only if nothing is streaming yet — in
    /// which case it stops it again afterwards, leaving the device as it found it. A session the
    /// caller already had running is never stopped.
    /// </remarks>
    public async Task<ChannelReadings> ReadChannelValuesAsync(
        string deviceId, int timeoutMs, CancellationToken cancellationToken)
    {
        var run = await RunLiveCaptureAsync(
            deviceId,
            Require(deviceId),
            setup => new LatestValueSink(setup.Channels),
            ClampLiveWindow(timeoutMs, MinReadTimeoutMs, MaxReadTimeoutMs),
            cancellationToken).ConfigureAwait(false);

        return new ChannelReadings(
            deviceId,
            run.SampleRateHz,
            run.Setup.StartedStream,
            run.Sink.ReportedChannelCount,
            Milliseconds(run.Outcome.Elapsed),
            run.DroppedSampleCount,
            run.Sink.UnexpectedSampleCount,
            ToReadings(run.Sink, run.Setup));
    }

    internal static IReadOnlyList<ChannelReading> ToReadings(LatestValueSink latest, LiveSetup setup) =>
        setup.Channels.Select((key, i) =>
        {
            var sample = latest.Latest(key);
            return new ChannelReading(
                key.Label,
                key.Number,
                key.Type.ToWire(),
                sample is { ScaledValue: var value } && double.IsFinite(value) ? value : null, // JSON has no NaN
                sample?.Timestamp,
                sample?.DeviceTimestamp,
                sample?.RawValue,
                setup.Labels[i].Name,
                setup.Labels[i].Unit);
        }).ToList();

    /// <summary>
    /// Captures a bounded block of live data: one row per sample tick, one column per enabled
    /// channel. Ends at whichever budget runs out first — <paramref name="durationMs"/> or
    /// <paramref name="maxRows"/>. With <paramref name="exportCsv"/> the rows go to a CSV file
    /// instead of into the result, so only the duration ends it.
    /// </summary>
    /// <inheritdoc cref="ReadChannelValuesAsync" path="/remarks"/>
    public async Task<CaptureResult> CaptureSamplesAsync(
        string deviceId, int durationMs, int maxRows, bool exportCsv, CancellationToken cancellationToken)
    {
        var rowBudget = exportCsv ? int.MaxValue : Math.Clamp(maxRows, 1, MaxCaptureRows);

        var run = await RunLiveCaptureAsync(
            deviceId,
            Require(deviceId),
            setup => new SampleRowSink(setup.Channels, rowBudget),
            ClampLiveWindow(durationMs, MinCaptureDurationMs, MaxCaptureDurationMs),
            cancellationToken).ConfigureAwait(false);

        var result = ToCaptureResult(deviceId, run, run.Sink.Complete());
        return exportCsv ? await MoveRowsToCsvAsync(result, cancellationToken).ConfigureAwait(false) : result;
    }

    /// <summary>
    /// Writes a capture's rows to a CSV file and takes them out of the result. Not gated by
    /// <c>--read-only</c>, for the reason <see cref="DownloadSdFileAsync"/> gives, and written to
    /// the same place under the same kind of name. Internal for testing.
    /// </summary>
    internal async Task<CaptureResult> MoveRowsToCsvAsync(CaptureResult capture, CancellationToken cancellationToken)
    {
        if (capture.Rows.Count == 0)
        {
            return capture with { CsvError = "No samples arrived, so no CSV was written." };
        }

        var id = NewCaptureId();
        var path = CapturePath(id);
        try
        {
            var sha256 = await WriteCaptureCsvAsync(path, capture, cancellationToken).ConfigureAwait(false);
            var kept = capture with { CaptureId = id, Sha256 = sha256, CsvPath = path, Rows = [] };
            _captures[id] = new StoredCapture(
                id, WireCaptureState.Complete, Error: null, File: null, kept);
            return kept;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The capture itself is done and its statistics stand, so the call still answers.
            _logger.LogWarning(ex, "Writing the capture to {Path} failed; its statistics are unaffected.", path);
            return capture with { CsvError = ex.Message, Rows = [] };
        }
    }

    /// <summary>
    /// A capture's id. Short, because an agent has to repeat it. Its file is created and never
    /// overwritten, so an id that was used before fails instead of naming two captures.
    /// </summary>
    private static string NewCaptureId() => $"cap-{Guid.NewGuid().ToString("N")[..12]}";

    /// <summary>The free space of the disk with a folder. A test sets it, so that no disk has to be filled.</summary>
    internal Func<string, long?> FreeDiskBytes { get; set; } = BackgroundCapture.FreeDiskBytes;

    internal static string CapturePath(string captureId) =>
        Path.Combine(Path.GetTempPath(), $"daqifi_{captureId}.csv");

    /// <summary>
    /// Starts a capture that goes on after this call, and waits until data arrives. The device is
    /// held for all of <paramref name="durationMs"/>, as every capture holds it; the tools that need
    /// it are refused meanwhile instead of left to wait (see <see cref="Require"/>).
    /// </summary>
    public async Task<StoredCapture> StartCaptureAsync(
        string deviceId, int durationMs, CancellationToken cancellationToken = default)
    {
        var device = Require(deviceId);
        var capture = new BackgroundCapture(
            NewCaptureId(), deviceId, device, ClampLiveWindow(durationMs, MinCaptureDurationMs, MaxBackgroundCaptureDurationMs),
            FreeDiskBytes);
        if (!_running.TryAdd(deviceId, capture))
        {
            throw Busy(_running.GetValueOrDefault(deviceId), deviceId);
        }

        // Not on this flow: the capture outlives the call.
        capture.Finished = Task.Run(() => RunInBackgroundAsync(capture, device), CancellationToken.None);
        try
        {
            await Task.WhenAny(capture.FirstSample, capture.Finished)
                .WaitAsync(FirstSampleTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A silent device: the capture goes on, and its row count of 0 says so.
        }
        catch (OperationCanceledException)
        {
            // Nobody got the id, so nobody could stop it.
            capture.Stop();
            throw;
        }

        var started = Find(capture.Id);
        return started is { State: WireCaptureState.Failed, Capture: null or { RowCount: 0 } }
            ? throw new InvalidOperationException(started.Error)
            : started;
    }

    /// <summary>
    /// Runs <paramref name="capture"/> to its end and keeps what it has, also when it fails part-way:
    /// the rows before an unplug are real, and the state says that they are not all of them.
    /// </summary>
    private async Task RunInBackgroundAsync(BackgroundCapture capture, DaqifiStreamingDevice device)
    {
        string? error = null;
        string? silence = null;
        LiveCaptureOutcome? outcome = null;
        try
        {
            var run = await RunLiveCaptureAsync(
                capture.DeviceId, device, capture.Begin, capture.Window, CancellationToken.None,
                endEarly: capture.StopRequested).ConfigureAwait(false);
            outcome = run.Outcome;
            silence = SilenceWarning(run.Outcome, run.SampleRateHz);
            if (run.Outcome.StreamEnded)
            {
                error = "The device's stream ended before the capture did.";
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _logger.LogWarning(ex, "Capture {CaptureId} on '{DeviceId}' failed.", capture.Id, capture.DeviceId);
        }

        var stopped = capture.StopRequested.IsCancellationRequested;
        var fileError = capture.End(outcome);
        error ??= fileError;
        if (!stopped || outcome?.SampleCount > 0)
        {
            // Somebody who stops a capture before its first sample knows why it has none.
            error ??= silence;
        }

        var state = error is not null ? WireCaptureState.Failed
            : stopped ? WireCaptureState.Stopped
            : WireCaptureState.Complete;

        // Kept before it stops running, so that get_capture finds it in one place or the other.
        _captures[capture.Id] = capture.Report(state, error);
        _running.TryRemove(capture.DeviceId, out _);
    }

    /// <summary>Ends a running capture early. One that has ended already is returned as it is.</summary>
    public async Task<StoredCapture> StopCaptureAsync(string captureId, CancellationToken cancellationToken = default)
    {
        if (_running.Values.FirstOrDefault(c => c.Id == captureId) is { } running)
        {
            running.Stop();
            await running.Finished.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        return await GetCaptureAsync(captureId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends the capture on a device that is about to be let go, so its file is complete. Bounded: one
    /// that still waits for another call to let go of the device ends when the device goes.
    /// </summary>
    private async Task StopCaptureOnAsync(string deviceId)
    {
        if (_running.TryGetValue(deviceId, out var running))
        {
            running.Stop();
            await Task.WhenAny(running.Finished, Task.Delay(CaptureStopTimeout)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// What a capture reported, or has so far, and whether its file still has the hash it was
    /// written with.
    /// </summary>
    public async Task<StoredCapture> GetCaptureAsync(string captureId, CancellationToken cancellationToken = default)
    {
        var stored = Find(captureId);
        if (stored.Capture is not { Sha256: { } sha256, CsvPath: { } path })
        {
            return stored;
        }

        try
        {
            var file = File.OpenRead(path);
            await using (file.ConfigureAwait(false))
            {
                var hash = Convert.ToHexStringLower(
                    await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
                return stored with { File = hash == sha256 ? WireCaptureFile.Unchanged : WireCaptureFile.Changed };
            }
        }
        catch (FileNotFoundException)
        {
            return stored with { File = WireCaptureFile.Missing };
        }
    }

    private StoredCapture Find(string captureId)
    {
        if (_running.Values.FirstOrDefault(c => c.Id == captureId) is { } running)
        {
            return running.Report(WireCaptureState.Running, error: null);
        }

        if (_captures.TryGetValue(captureId, out var stored))
        {
            return stored;
        }

        var known = _captures.Keys.Concat(_running.Values.Select(c => c.Id)).Order().ToList();
        throw new InvalidOperationException(
            $"No capture '{captureId}'. This server knows the captures it wrote to a file since it started: "
            + (known.Count == 0
                ? "none yet; use start_capture, or capture_samples with exportCsv."
                : $"{string.Join(", ", known)}."));
    }

    /// <summary>A capture that has a finished file to query.</summary>
    private CaptureResult RequireCapture(string captureId) => Find(captureId) switch
    {
        { State: WireCaptureState.Running } => throw new InvalidOperationException(
            $"Capture '{captureId}' is still running, so its file is not finished. Its statistics so far are in "
            + "get_capture; call stop_capture to query it now."),
        { Capture: { Sha256: not null } capture } => capture,
        { Capture: var capture, Error: var error } => throw new InvalidOperationException(
            $"Capture '{captureId}' has no complete file to query. {error ?? capture?.CsvError}"),
    };

    private static InvalidOperationException Busy(BackgroundCapture? running, string deviceId) => new(
        $"Capture '{running?.Id}' is running on '{deviceId}' and holds the device until it ends. "
        + "Call stop_capture to end it now and keep its data; get_capture shows what it has so far.");

    /// <summary>The figures of a window of a kept capture. See <see cref="CaptureQueries"/>.</summary>
    public Task<CaptureMeasurement> MeasureCaptureAsync(
        string captureId, string[]? columns, double startMs, double? endMs, int slices,
        CancellationToken cancellationToken = default)
    {
        var capture = RequireCapture(captureId);
        return Task.Run(
            () => CaptureQueries.Measure(capture, columns, startMs, endMs, slices, cancellationToken), cancellationToken);
    }

    /// <summary>Where a channel of a kept capture was past a threshold. See <see cref="CaptureQueries"/>.</summary>
    public Task<CaptureEvents> FindCaptureEventsAsync(
        string captureId, string column, WireThresholdSide side, double threshold, double minDurationMs,
        double mergeGapMs, double startMs, double? endMs, int skip, int maxEvents,
        CancellationToken cancellationToken = default)
    {
        var capture = RequireCapture(captureId);
        return Task.Run(
            () => CaptureQueries.FindEvents(
                capture, column, side, threshold, minDurationMs, mergeGapMs, startMs, endMs, skip, maxEvents, cancellationToken),
            cancellationToken);
    }

    /// <summary>Checks a kept capture against limits and writes a report. See <see cref="CaptureTests"/>.</summary>
    public Task<CaptureTestResult> TestCaptureAsync(
        string captureId, string name, CaptureLimit[] limits, string? conditions, bool withDeviceId = false,
        CancellationToken cancellationToken = default)
    {
        var capture = RequireCapture(captureId);
        var stored = Find(captureId);
        return Task.Run(
            () => CaptureTests.Run(stored, capture, name, limits, conditions, withDeviceId, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Writes a capture's rows to a file. One that could not be finished is deleted. Internal for testing.
    /// </summary>
    /// <returns>The SHA-256 of the file.</returns>
    internal static Task<string> WriteCaptureCsvAsync(
        string path, CaptureResult capture, CancellationToken cancellationToken) => Task.Run(
        () =>
        {
            using var file = new CaptureFile(path, capture.Statistics.Select(s => (s.Column, s.Unit)));
            try
            {
                foreach (var row in capture.Rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    file.Write(row);
                }

                return file.Finish();
            }
            catch
            {
                file.Dispose();
                TryDelete(path);
                throw;
            }
        },
        cancellationToken);

    /// <summary>
    /// Captures a block of live data and drives a digital channel part-way through it, so an edge
    /// this server causes and the analog response to it land in the same rows. The pin is put at
    /// the opposite level first, driven to <paramref name="high"/> <paramref name="delayMs"/>
    /// after the first sample, and — when <paramref name="pulseWidthMs"/> is positive — returned
    /// to that opposite level afterwards.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The writes happen inside the capture's own exclusive section. They have to:
    /// <see cref="CaptureSamplesAsync"/> holds the device for its whole window, so a separate
    /// <c>set_digital_output</c> can only land before the capture or after it, seconds from the
    /// rows it was meant to appear in.
    /// </para>
    /// <para>
    /// The baseline is written rather than assumed because nothing knows the pin's level
    /// otherwise — Core records no commanded value, and the stream only reports a pin whose
    /// channel is enabled. Establishing it is what makes "the edge" a real transition and gives a
    /// pulse a level to return to.
    /// </para>
    /// </remarks>
    public async Task<DriveAndCaptureResult> DriveAndCaptureAsync(
        string deviceId,
        int channel,
        bool high,
        int delayMs,
        int pulseWidthMs,
        int durationMs,
        int maxRows,
        CancellationToken cancellationToken,
        bool exportCsv = false)
    {
        RequireControl();
        var device = Require(deviceId);
        var ch = RequireDigitalChannel(device, channel);

        var rowBudget = exportCsv ? int.MaxValue : Math.Clamp(maxRows, 1, MaxCaptureRows);
        var window = ClampLiveWindow(durationMs, MinCaptureDurationMs, MaxCaptureDurationMs);
        var (delay, pulseWidth) = ClampStimulus(delayMs, pulseWidthMs, window);

        DigitalStimulus? stimulus = null;
        var run = await RunLiveCaptureAsync(
            deviceId,
            device,
            setup => new SampleRowSink(setup.Channels, rowBudget),
            window,
            cancellationToken,
            channels => stimulus = ArmDigitalStimulus(
                deviceId, device, ch, channels, high, delay, pulseWidth, StimulusWait))
            .ConfigureAwait(false);

        var capture = ToCaptureResult(deviceId, run, run.Sink.Complete());
        if (exportCsv)
        {
            capture = await MoveRowsToCsvAsync(capture, cancellationToken).ConfigureAwait(false);
        }

        return new DriveAndCaptureResult(
            deviceId,
            ch.ChannelNumber,
            high,
            (int)delay.TotalMilliseconds,
            pulseWidth is { } width ? (int)width.TotalMilliseconds : null,
            stimulus!.EdgeIssuedAtMs,
            stimulus.ReleaseIssuedAtMs,
            stimulus.IsAsserted ? high : !high,
            capture);
    }

    /// <summary>
    /// Fits a stimulus inside the capture window it rides on: the edge no later than the window's
    /// end, and a pulse no longer than what is left after it. Clamped rather than rejected for the
    /// reason <see cref="ClampLiveWindow"/> is, and the result reports what was used. Zero or less
    /// for <paramref name="pulseWidthMs"/> means no pulse — the pin stays where the edge put it.
    /// Internal for testing.
    /// </summary>
    internal static (TimeSpan Delay, TimeSpan? PulseWidth) ClampStimulus(int delayMs, int pulseWidthMs, TimeSpan window)
    {
        var windowMs = (int)window.TotalMilliseconds;
        var delay = Math.Clamp(delayMs, 0, windowMs);

        TimeSpan? pulseWidth = pulseWidthMs <= 0
            ? null
            : TimeSpan.FromMilliseconds(Math.Min(pulseWidthMs, Math.Max(1, windowMs - delay)));

        return (TimeSpan.FromMilliseconds(delay), pulseWidth);
    }

    /// <summary>
    /// Checks that a stimulus can run on this capture, puts the pin at its baseline level, and
    /// returns the stimulus ready to start. Runs inside the capture's exclusive section, before
    /// the stream is started, so a refusal here leaves the device untouched.
    /// </summary>
    private static DigitalStimulus ArmDigitalStimulus(
        string deviceId,
        IStreamingDevice streaming,
        IDigitalChannel channel,
        IReadOnlyList<ChannelKey> captured,
        bool high,
        TimeSpan delay,
        TimeSpan? pulseWidth,
        Func<TimeSpan, CancellationToken, Task>? wait)
    {
        // Inside the exclusive section for the reason SetDigitalDirectionAsync gives (#449), and
        // it covers every write the stimulus makes: nothing can enable PWM until the capture ends.
        RequirePwmDisabled(channel);

        // Required rather than advised. The capture exists to show an analog response, and a
        // Nyquist with only digital channels enabled often does not start streaming at all — the
        // edge would then never fire (it waits for a first sample) and the call would return an
        // empty capture that reads like a dead input.
        if (captured.All(c => c.Type != ChannelType.Analog))
        {
            throw new InvalidOperationException(
                $"No analog channel is enabled on '{deviceId}', so there is no response to record "
                + "(and a digital-only stream often does not start). Enable at least one with "
                + "configure_analog_channels, then call drive_and_capture again.");
        }

        DriveDigitalOutput(streaming, channel, !high);

        return new DigitalStimulus(level => streaming.SetDioValue(channel, level), high, delay, pulseWidth, wait);
    }

    /// <summary>The result of a run whose sink has all its rows, or has them so far.</summary>
    internal static CaptureResult ToCaptureResult(
        string deviceId, LiveRun<SampleRowSink> run, IReadOnlyList<CaptureRow> rows) => new(
            deviceId,
            run.SampleRateHz,
            run.Setup.StartedStream,
            Milliseconds(run.Outcome.Elapsed),
            run.Sink.RowCount,
            run.Sink.SampleCount,
            run.DroppedSampleCount,
            run.Sink.UnexpectedSampleCount,
            RateHz(run.Sink.RowCount, run.Outcome.DataElapsed),
            RateHz(run.Sink.RowCount, run.Sink.RowSpan),
            run.Sink.RowSpan.TotalMilliseconds,
            run.Sink.RowBudgetFilled,
            run.Sink.Statistics(run.Setup.Labels),
            CaptureId: null,
            Sha256: null,
            CsvPath: null,
            CsvError: null,
            run.Setup.Channels.Select(c => c.Label).ToList(),
            rows)
        {
            Warning = SilenceWarning(run.Outcome, run.SampleRateHz),
            LongestSilenceMs = Milliseconds(run.Outcome.LongestSilence),
        };

    /// <summary>
    /// What to say about a capture that ended without data, or <c>null</c>. The link can stay up while
    /// the data stops, and nothing else in the result shows it: the rates are measured between the
    /// first sample and the last. Internal for testing.
    /// </summary>
    internal static string? SilenceWarning(LiveCaptureOutcome outcome, int sampleRateHz)
    {
        if (outcome.SampleCount == 0)
        {
            return "No data arrived during the capture.";
        }

        // Ten sample periods, and more than a slow moment of the link or this machine.
        return outcome.SilenceAtEnd.TotalMilliseconds > Math.Max(500, 10_000 / Math.Max(1, sampleRateHz))
            ? $"No data arrived in the last {Milliseconds(outcome.SilenceAtEnd)} ms of the capture."
            : null;
    }

    /// <summary>A duration as the whole milliseconds every duration on the wire is given in.</summary>
    private static long Milliseconds(TimeSpan duration) => (long)Math.Round(duration.TotalMilliseconds);

    /// <summary>
    /// Rows per second over <paramref name="span"/>, which covers the gaps <i>between</i> the rows —
    /// hence one interval fewer than there are rows. Zero when there is no span to divide by, which
    /// is every capture short enough to hold one row or none.
    /// </summary>
    private static double RateHz(int rowCount, TimeSpan span) =>
        rowCount > 1 && span > TimeSpan.Zero ? Math.Round((rowCount - 1) / span.TotalSeconds, 1) : 0;

    /// <summary>Everything one live-data tool call comes back with, all of it decided under the device's lock.</summary>
    internal readonly record struct LiveRun<TSink>(
        TSink Sink,
        LiveSetup Setup,
        LiveCaptureOutcome Outcome,
        long DroppedSampleCount,
        int SampleRateHz);

    /// <summary>What a live-data run settled before its first sample, and keeps to its end.</summary>
    internal readonly record struct LiveSetup(
        IReadOnlyList<ChannelKey> Channels, IReadOnlyList<ChannelLabel> Labels, bool StartedStream);

    /// <summary>
    /// Runs one live-data tool call: takes the device exclusively, decides whether this call has to
    /// start the stream, builds the sink over the channels that are enabled at that moment, reads
    /// into it for <paramref name="window"/>, and stops the stream again if it started one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every decision is made <b>inside</b> the exclusive block on purpose. Deciding outside it —
    /// the obvious shape, since the answers are all readable without the lock — leaves room for
    /// another tool call to land in between and turn each answer stale: a capture would stop a
    /// stream someone else had started, or align its columns to a channel set that was
    /// reconfigured while it waited for the lock.
    /// </para>
    /// <para>
    /// The device is held for the whole capture, which is far longer than the sequences the other
    /// tools hold it for, and that is the point: a <c>configure_*</c> landing mid-capture would
    /// change the channel set the rows are aligned to and the data would silently stop meaning what
    /// its columns say. The budgets that bound a capture are what keep that block bounded.
    /// </para>
    /// <para>
    /// Holding it is also why a capture that drives a pin has to do so from in here:
    /// <paramref name="armStimulus"/> is the only way a digital write can land inside the window
    /// rather than queue up behind it. Whatever it asserts is released before the block is left.
    /// </para>
    /// </remarks>
    private async Task<LiveRun<TSink>> RunLiveCaptureAsync<TSink>(
        string deviceId,
        DaqifiStreamingDevice device,
        Func<LiveSetup, TSink> createSink,
        TimeSpan window,
        CancellationToken cancellationToken,
        Func<IReadOnlyList<ChannelKey>, DigitalStimulus>? armStimulus = null,
        CancellationToken endEarly = default)
        where TSink : ILiveSampleSink
    {
        ILiveSampleSource live = device;

        return await device.RunExclusiveAsync(async ct =>
        {
            RequireNotLoggingToSdCard(device, deviceId);
            var startStream = DecideStreamOwnership(device.IsStreaming, _options.ReadOnly);
            var enabled = RequireEnabledChannels(device, deviceId);

            // Before a stimulus is armed, so that a refused capture drives no pin.
            if (startStream)
            {
                await RequireNoOtherStreamAsync(device, deviceId, ct).ConfigureAwait(false);
            }

            var setup = new LiveSetup(
                enabled.Select(ChannelKey.For).ToList(), enabled.Select(ChannelLabel.For).ToList(), startStream);
            var sink = createSink(setup);
            var stimulus = armStimulus?.Invoke(setup.Channels);

            // What a failed stimulus write stops the capture with. Its own token, so that ending
            // can never be mistaken for the window elapsing — which would return a capture that
            // looks complete — and the caller's token is left to mean what it says.
            using var stimulusFailed = stimulus is null
                ? null
                : CancellationTokenSource.CreateLinkedTokenSource(ct);

            // A device-wide running total, so what this capture cost is the difference across it.
            var droppedBefore = live.DroppedLiveSampleCount;
            LiveCaptureOutcome outcome;
            long dropped;
            int sampleRateHz;
            var completed = false;
            try
            {
                // Started here, on this flow, and not from a timer or Task.Run of its own: Core
                // parks a Send from any flow that does not own the device's operation lock until
                // the exclusive block ends, which for a stimulus is after the capture it was
                // meant to appear in. The ownership is an AsyncLocal, so the schedule inherits it
                // by being started inside the block.
                stimulus?.Start(onFailure: stimulusFailed!.Cancel);

                outcome = await LiveSampleCapture.DrainAsync(
                    live.StreamSamplesAsync(LiveBufferSamples),
                    stimulus is null ? sink : new FirstSampleTap(sink, stimulus.OnFirstSample),
                    window,
                    startStream ? device.StartStreaming : null,
                    stimulusFailed?.Token ?? ct,
                    stimulus is null ? null : stimulus.Disarm,
                    endEarly).ConfigureAwait(false);

                dropped = live.DroppedLiveSampleCount - droppedBefore;
                sampleRateHz = device.SampleRateHz;

                // The drain can return normally with the caller's cancel already in: the sample
                // that fills the row budget ends the loop before another read could notice it.
                // A cancelled call must not be counted a success — for a stimulus that is the
                // difference between a step being rolled back and being left asserted for a
                // caller who has stopped listening.
                ct.ThrowIfCancellationRequested();

                if (startStream && outcome.SampleCount == 0)
                {
                    await ThrowIfTheStreamDidNotStartAsync(device, deviceId, ct).ConfigureAwait(false);
                }

                completed = true;
            }
            finally
            {
                // The pin first: an output left asserted reaches whatever is wired to it, and that
                // outranks a stream left running. On every way out — the window ending, an error,
                // a cancel. When the capture did not complete this never throws, so whatever ended
                // it is what the caller hears; when a stimulus write is what ended it, that
                // write's failure is thrown from here and replaces the cancellation it was
                // stopped with. Held rather than thrown straight away, so the stream is still
                // stopped and a failure there cannot push this one out of sight.
                ExceptionDispatchInfo? stimulusFailure = null;
                if (stimulus is not null)
                {
                    try
                    {
                        await stimulus.FinishAsync(captureCompleted: completed).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        stimulusFailure = ExceptionDispatchInfo.Capture(ex);
                    }
                }

                if (startStream)
                {
                    try
                    {
                        device.StopStreaming();
                    }
                    catch (DeviceNotConnectedException)
                    {
                        // The device went away mid-capture, which the capture itself is already
                        // throwing about. Nothing to stop, and that exception is the useful one.
                    }
                    catch (Exception ex) when (stimulus is not null)
                    {
                        // The call is failing after all, on the last thing it does — so a step
                        // that was rightly left in place a moment ago is now one nobody will be
                        // told about. Put it back before the failure leaves.
                        stimulus.RestoreAfterFailure();

                        if (stimulusFailure is null)
                        {
                            throw;
                        }

                        // Two failures, and the pin is the one that matters more: it leads, and
                        // the stream is named after it rather than instead of it.
                        var pinFailure = stimulusFailure.SourceException;
                        throw new InvalidOperationException(
                            $"{pinFailure.Message} Stopping the stream afterwards also failed, so it may "
                            + $"still be running: {ex.Message}",
                            pinFailure);
                    }
                }

                stimulusFailure?.Throw();
            }

            return new LiveRun<TSink>(
                sink,
                setup,
                outcome,
                dropped,
                sampleRateHz);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Refuses a capture that would take over the stream or the recording of another program. The
    /// board takes a start then, and its samples would be reported under the wrong channels.
    /// </summary>
    private static async Task RequireNoOtherStreamAsync(
        DaqifiStreamingDevice device, string deviceId, CancellationToken cancellationToken)
    {
        try
        {
            await device.EnsureStartTakesNoStreamOverAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DeviceInUseByOtherClientException ex)
        {
            throw new InvalidOperationException(
                $"Another program streams or records on device '{deviceId}', or it closed and left its stream "
                + "running, and a live capture would end that. Nothing was changed. Ask the user. If no other "
                + "program uses the device, or the user wants to end it from here, call disconnect_device and "
                + "then connect_device: connecting stops it. Otherwise stop it in that program, then try again.", ex);
        }
        catch (DeviceCommandFailedException ex)
        {
            throw new InvalidOperationException(
                $"Device '{deviceId}' did not say whether another program streams or records on it, so no "
                + "capture was started. Nothing was changed. Try again. If this happens again, ask the user, then "
                + "call disconnect_device and connect_device: connecting stops what is running.", ex);
        }
    }

    /// <summary>
    /// Asks a device that sent no sample in the whole window whether it streams at all, and fails
    /// the call when it says that it does not. An empty result would read like a dead input.
    /// </summary>
    /// <remarks>
    /// Asked only after an empty window. A question during a stream costs samples, so a capture that
    /// got any is not disturbed. A device that streams, or that does not answer the question, gets
    /// its empty result: a slow stream can have nothing to send in a short window.
    /// </remarks>
    private static async Task ThrowIfTheStreamDidNotStartAsync(
        DaqifiStreamingDevice device, string deviceId, CancellationToken cancellationToken)
    {
        var (isStreaming, _) = await device.QueryStreamingStateAsync(StreamingStateTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (isStreaming != false)
        {
            return;
        }

        // The start was the last command that could fail, so the newest entry is its refusal.
        var errors = await device.DrainErrorQueueAsync(StartRefusalQueueReads, cancellationToken).ConfigureAwait(false);
        var reason = errors.Count > 0
            ? $" It reported: {errors[^1]}."
            : " It gave no reason.";

        throw new InvalidOperationException(
            $"Device '{deviceId}' did not start to stream, so no samples arrived.{reason} It can refuse while its "
            + "power is off (standby), while an SD card transfer is still running, or with no analog channel "
            + "enabled. Correct that and try again.");
    }

    /// <summary>How long the device has for its answer whether it streams.</summary>
    private static readonly TimeSpan StreamingStateTimeout = TimeSpan.FromSeconds(1);

    /// <summary>The most entries read from the error queue to find out why a start was refused.</summary>
    private const int StartRefusalQueueReads = 16;

    /// <summary>
    /// Refuses a live read while the device is recording to its SD card. A card recording routes
    /// the device's data to the card instead of to this machine, so a capture would wait out its
    /// whole window and return nothing — and, because a recording also reads as "streaming", it
    /// would look to the rest of this path like a session someone else had started.
    /// </summary>
    private static void RequireNotLoggingToSdCard(ISdCardOperations sd, string deviceId)
    {
        if (sd.IsLoggingToSdCard)
        {
            throw new InvalidOperationException(
                $"Device '{deviceId}' is logging to its SD card, which sends the data to the card "
                + "instead of to this machine, so no live samples arrive here. Call stop_sd_logging "
                + "first, then read live values or download_sd_file to read what was recorded.");
        }
    }

    /// <summary>
    /// The whole of the live tools' <c>--read-only</c> rule, kept apart from the device so it can be
    /// tested without one: starting a stream is a change, reading one is not.
    /// </summary>
    /// <remarks>
    /// <paramref name="isStreaming"/> knows only a stream this server started, and Core decodes no
    /// other one. A read-only server starts none, so in practice it refuses every live read.
    /// </remarks>
    /// <returns><c>true</c> when the caller must start the stream (and stop it again afterwards).</returns>
    internal static bool DecideStreamOwnership(bool isStreaming, bool readOnly)
    {
        if (isStreaming)
        {
            return false;
        }

        if (readOnly)
        {
            throw new InvalidOperationException(
                "Server is running in --read-only mode, so it does not start this device's stream, and "
                + "there is nothing to read. If another program is streaming from the device, that "
                + "stream was left running, but it cannot be read here.");
        }

        return true;
    }

    /// <summary>
    /// The enabled channels a capture reads, analog first and each type in channel order — the
    /// column order every row is aligned to.
    /// </summary>
    private static IReadOnlyList<IChannel> RequireEnabledChannels(IStreamingDevice device, string deviceId)
    {
        var channels = Snapshot(device)
            .Where(c => c.IsEnabled)
            .OrderBy(c => c.Type == ChannelType.Analog ? 0 : 1)
            .ThenBy(c => c.ChannelNumber)
            .ToList();

        if (channels.Count == 0)
        {
            throw new InvalidOperationException(
                $"No channels are enabled on '{deviceId}', so the device has nothing to send. "
                + "Enable at least one with configure_analog_channels or configure_digital_channels.");
        }

        return channels;
    }

    /// <summary>
    /// Clamps a caller-supplied millisecond budget into the range a capture supports. Clamped
    /// rather than rejected: unlike a sample rate, a budget outside the range still has an obvious
    /// intent ("as long as you'll give me"), and the result reports the duration actually used.
    /// Internal for testing.
    /// </summary>
    internal static TimeSpan ClampLiveWindow(int milliseconds, int minimum, int maximum) =>
        TimeSpan.FromMilliseconds(Math.Clamp(milliseconds, minimum, maximum));

    // ------------------------------------------------------------------ shutdown

    /// <summary>
    /// Best-effort teardown of every connected device. Called on process shutdown so serial ports
    /// are released (and an SD capture this server started is stopped) instead of being left held.
    /// </summary>
    public async Task ShutdownAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var registration in _registry.Devices)
            {
                try
                {
                    await StopCaptureOnAsync(registration.Key).ConfigureAwait(false);
                    ISdCardOperations sd = registration.Device;
                    if (sd.IsLoggingToSdCard)
                    {
                        await sd.StopSdCardLoggingAsync().ConfigureAwait(false);
                    }
                }
                catch { /* best effort */ }
            }

            // Clear disconnects and disposes every registered device.
            _registry.Clear();
        }
        finally
        {
            _gate.Release();
        }
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// Files an already-connected device under <paramref name="deviceId"/>, as if
    /// <see cref="ConnectAsync"/> had produced it.
    /// </summary>
    /// <remarks>
    /// Exists so the tool surface can be exercised against a device double (#465). Every tool
    /// past <see cref="Require"/> — which is all of the configuration, digital, PWM and rate
    /// logic — is otherwise reachable only with hardware attached, which is why the whole of
    /// this server's test coverage used to stop at "nothing is connected". Deliberately
    /// <c>internal</c>: the supported way in is <see cref="ConnectAsync"/>, which owns discovery
    /// lookup and the duplicate-device policy this bypasses.
    /// </remarks>
    internal void RegisterConnectedDevice(
        string deviceId, DaqifiStreamingDevice device, IDeviceInfo? foundAs = null) =>
        _registry.Register(device, foundAs, key: deviceId);

    /// <summary>
    /// Remembers where <paramref name="deviceId"/> was found, for <see cref="ConnectAsync"/>.
    /// Internal so a test can connect to a board it stands up itself.
    /// </summary>
    internal void AddDiscovered(string deviceId, IDeviceInfo info) => _discovered[deviceId] = info;

    /// <summary>
    /// Holds the connection-registry gate until <paramref name="release"/> completes, and
    /// completes <paramref name="acquired"/> once the gate is held. Exists so tests can prove a
    /// cancelled <see cref="DisconnectAsync"/> does not sit out the wait.
    /// </summary>
    internal async Task HoldRegistryGateAsync(TaskCompletionSource acquired, Task release)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            acquired.SetResult();
            await release.ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// A connected device that no background capture holds. Refused here rather than left to queue
    /// for the device: that capture can have hours to go.
    /// </summary>
    private DaqifiStreamingDevice Require(string deviceId)
    {
        var device = RequireConnected(deviceId);
        return _running.TryGetValue(deviceId, out var running) ? throw Busy(running, deviceId) : device;
    }

    /// <summary>A connected device, for a call that only reads what this server knows of it.</summary>
    private DaqifiStreamingDevice RequireConnected(string deviceId)
    {
        if (!_registry.TryGet(deviceId, out var registration))
        {
            throw new InvalidOperationException(
                $"Device '{deviceId}' is not connected. Call connect_device first.");
        }
        if (!registration!.Device.IsConnected)
        {
            // Evict by reference so only the exact stale instance we inspected is removed: a
            // concurrent reconnect may already have replaced it with a live one under the same id.
            _registry.Remove(registration.Device);
            throw new InvalidOperationException($"Device '{deviceId}' is no longer connected.");
        }
        return registration.Device;
    }

    // Best-effort: a device that doesn't support the capability document (or a query that
    // fails/times out) just leaves CurrentMaximumSampleRateHz stale or absent, and SetSampleRateAsync
    // falls back to the board-derived ceiling. Not fatal to the channel-configuration call that
    // triggered the refresh. Skipped outright while streaming/logging: ReadCapabilityDocumentAsync
    // runs a text-mode exchange that stops decoding protobuf frames, which Core documents as unsafe
    // to call while streaming (SD logging sets IsStreaming too) — leaving the cap stale here is
    // preferable to disrupting an active session.
    private async Task RefreshCapabilityDocumentAsync(IStreamingDevice device)
    {
        if (device.IsStreaming)
        {
            return;
        }

        try
        {
            await device.ReadCapabilityDocumentAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Capability-document refresh failed for '{DeviceId}'; set_sample_rate will keep using the last-known cap.", device.Metadata.SerialNumber);
        }
    }

    private void RequireControl()
    {
        if (_options.ReadOnly)
        {
            throw new InvalidOperationException(
                "Server is running in --read-only mode; configuration and logging are disabled.");
        }
    }

    /// <summary>Lock-protected channel snapshot so callers never fold the live view while the consumer thread repopulates it.</summary>
    private static IReadOnlyList<IChannel> Snapshot(IStreamingDevice device) => device.GetChannelsSnapshot();

    private static IReadOnlyList<int> EnabledAnalog(IStreamingDevice device) => Snapshot(device)
        .Where(c => c.Type == ChannelType.Analog && c.IsEnabled)
        .Select(c => c.ChannelNumber)
        .OrderBy(n => n)
        .ToList();

    private static IReadOnlyList<int> EnabledDigital(IStreamingDevice device) => Snapshot(device)
        .Where(c => c.Type == ChannelType.Digital && c.IsEnabled)
        .Select(c => c.ChannelNumber)
        .OrderBy(n => n)
        .ToList();

    private static IReadOnlyList<IAnalogOutputChannel> AnalogOutputs(IStreamingDevice device) => Snapshot(device)
        .OfType<IAnalogOutputChannel>()
        .OrderBy(c => c.ChannelNumber)
        .ToList();

    /// <summary>
    /// Resolves a device for analog output, refusing hardware that has none.
    /// </summary>
    /// <remarks>
    /// The board gate names the real reason, where a missing channel would only say there is none.
    /// <see cref="IDevice.Supports"/> answers <c>true</c>
    /// for a device that has not reported its part number yet, so this refuses only boards that
    /// have actually identified themselves as something other than a Nyquist 3.
    /// </remarks>
    private DaqifiStreamingDevice RequireAnalogOutput(string deviceId)
    {
        var device = Require(deviceId);

        if (!device.Supports(DeviceFeature.AnalogOutput))
        {
            throw new InvalidOperationException(
                $"Device '{deviceId}' has no analog outputs. Analog output (DAC) is fitted to Nyquist 3 "
                + $"hardware only, and this device reports itself as {device.Metadata.DeviceType}. Use "
                + "set_digital_output or set_pwm_output to drive a pin on this board.");
        }

        return device;
    }

    /// <summary>
    /// Finds an analog output by number, refusing one the device did not describe.
    /// </summary>
    private static IAnalogOutputChannel RequireAnalogOutputChannel(
        IStreamingDevice device, string deviceId, int channelNumber)
    {
        // Ahead of the lookup, so a negative number is answered the same way whatever the device
        // happens to have described.
        if (channelNumber < 0)
        {
            throw new InvalidOperationException(
                $"Analog output channel {channelNumber} is not a channel number; it must be 0 or greater.");
        }

        var outputs = AnalogOutputs(device);
        if (outputs.Count == 0)
        {
            throw new InvalidOperationException(
                $"Device '{deviceId}' has described no analog outputs, so there is none to address. They come "
                + "from its capability document, which is read when the device connects; reconnect it to read "
                + "the document again.");
        }

        return outputs.FirstOrDefault(c => c.ChannelNumber == channelNumber)
            ?? throw new InvalidOperationException(
                $"Unknown analog output channel {channelNumber} on device '{deviceId}'. This device has "
                + $"analog outputs: {string.Join(", ", outputs.Select(c => c.ChannelNumber))}.");
    }

    private static IDigitalChannel RequireDigitalChannel(IStreamingDevice device, int channelNumber)
    {
        var digital = Snapshot(device).OfType<IDigitalChannel>().ToList();
        var match = digital.FirstOrDefault(c => c.ChannelNumber == channelNumber);
        if (match is null)
        {
            throw new InvalidOperationException(
                $"Unknown digital channel {channelNumber}. This device has digital channels: " +
                $"{string.Join(", ", digital.Select(c => c.ChannelNumber).OrderBy(n => n))}.");
        }
        return match;
    }

    /// <summary>
    /// Fails fast with MCP-actionable guidance when PWM is enabled on <paramref name="channel"/>,
    /// rather than letting the call reach Core and surface its SDK-oriented
    /// <see cref="InvalidOperationException"/> message (which points at <c>SetPwmEnabled</c>, a
    /// method MCP callers have no tool for) — see #449. The check is the channel's
    /// <see cref="IDigitalChannel.Mode"/>, the same one Core makes (#945); only the wording of
    /// the refusal is this server's own.
    /// </summary>
    private static void RequirePwmDisabled(IDigitalChannel channel)
    {
        if (channel.Mode == DigitalPinMode.Pwm)
        {
            throw new InvalidOperationException(
                $"Channel {channel.ChannelNumber} has PWM enabled; the firmware ignores digital direction/state " +
                "commands while PWM is running. Call disable_pwm_output on this channel first.");
        }
    }

    /// <summary>
    /// The ids for one discovery pass, index for index. Internal for testing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>&lt;connectionType&gt;:&lt;serial number&gt;</c>, so the id follows the unit rather than
    /// the port or lease it happens to be at (issue #1042). The transport is part of it because
    /// connecting is a choice of transport: SD-card work needs USB, and one unit reachable both
    /// ways is two entries.
    /// </para>
    /// <para>
    /// A device that did not report a serial number falls back to where it was found: the port for
    /// USB; the MAC address, then the IP address, for WiFi. So does the second of two entries that
    /// would otherwise share an id within a pass, because one id must not stand for two
    /// connections. A fallback id is only as stable as that address. It stays valid for the
    /// connection opened under it even once the serial number is known.
    /// </para>
    /// </remarks>
    internal static IReadOnlyList<string> MintIds(IReadOnlyList<IDeviceInfo> infos)
    {
        var ids = new List<string>(infos.Count);
        foreach (var info in infos)
        {
            var fallback = FallbackName(info) ?? info.Name;
            var id = MintId(info.ConnectionType, KnownSerialNumber(info.SerialNumber) ?? fallback);
            if (ids.Contains(id))
            {
                id = MintId(info.ConnectionType, fallback);
            }

            ids.Add(id);
        }

        return ids;

        static string? FallbackName(IDeviceInfo info) => info.ConnectionType == ConnectionType.Wifi
            ? KnownMacAddress(info.MacAddress) ?? Address(info)
            : Address(info);
    }

    private static string MintId(ConnectionType connectionType, string name) =>
        $"{ToolRegistration.WireName(connectionType.ToWire())}:{name}";

    /// <summary>
    /// The MAC address in lowercase, or <c>null</c> when the device did not report one. All zeros is
    /// the firmware's value for a radio it has not read yet, not an address.
    /// </summary>
    private static string? KnownMacAddress(string? macAddress) =>
        macAddress?.Trim().ToLowerInvariant() is { Length: > 0 } mac && mac.Any(c => c is not ('0' or '-' or ':'))
            ? mac
            : null;

    /// <summary>
    /// The serial number, or <c>null</c> when the device did not report one. Core renders the
    /// protobuf field as it is, so a status message that left it out reads as <c>"0"</c>.
    /// </summary>
    private static string? KnownSerialNumber(string? serialNumber) =>
        serialNumber?.Trim() is { Length: > 0 } serial && serial != "0" ? serial : null;

    /// <summary>Where a device was found: its port, or its IP address.</summary>
    internal static string? Address(IDeviceInfo info) => info.ConnectionType switch
    {
        ConnectionType.Serial => info.PortName,
        ConnectionType.Wifi => info.IpAddress?.ToString(),
        _ => null,
    };
}
