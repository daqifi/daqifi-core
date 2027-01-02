using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using Daqifi.Core.Device.Discovery;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Export;
using Daqifi.Mcp.Tools;
using Microsoft.Extensions.Logging;

namespace Daqifi.Mcp;

/// <summary>
/// Agent-facing facade over <c>Daqifi.Core</c>. Owns device discovery results and the set of
/// connected devices, and translates the high-level tool surface into the real SDK calls
/// (<see cref="DaqifiDeviceRegistry"/>, <see cref="IStreamingDevice"/> channel APIs,
/// <see cref="ISdCardOperations"/>). One instance is shared by all tool calls.
/// The tools for the SD card are in <see cref="SdLogs"/>, and the ones for live data in <see cref="Captures"/>.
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
    private readonly BoardAccess _boards;

    /// <summary>
    /// Serializes changes to the connection registry — connect, disconnect, shutdown. Device-level
    /// serialization is Core's job now (see the class remarks), so this no longer stands between
    /// two tool calls that touch different devices.
    /// </summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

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

    /// <summary>The tools for the SD card.</summary>
    internal SdLogs SdLogs { get; }

    /// <summary>The tools for live data.</summary>
    internal Captures Captures { get; }

    public DaqifiAgent(ServerOptions options, ILogger<DaqifiAgent>? logger = null)
    {
        _options = options;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<DaqifiAgent>.Instance;
        _boards = new BoardAccess(options);
        SdLogs = new SdLogs(_boards, _logger);
        Captures = new Captures(_boards, _logger);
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
    private bool IsConnectedHere(string portName) => _boards.Registry.Devices.Any(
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
                result = await _boards.Registry
                    .ConnectAsync(
                        info, deviceId, _options.ReadOnly ? DeviceConnectionOptions.Observing : null, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (_options.ReadOnly
                && ex is (ScpiInitializationErrorException or ChannelPopulationTimeoutException))
            {
                throw ReadOnlyConnectRefused(ex);
            }

            var registration = AcceptConnection(_boards.Registry, deviceId, info, result);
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

        if (BoardAccess.KnownSerialNumber(requested.SerialNumber) is { } wanted
            && BoardAccess.KnownSerialNumber(connected.SerialNumber) is { } actual)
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
            await Captures.StopCaptureOnAsync(deviceId).ConfigureAwait(false);
            var device = _boards.Registry.Devices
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
                WasConnected: _boards.Registry.Remove(deviceId),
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
        .. BoardAccess.Snapshot(device).OfType<IDigitalChannel>()
            .Where(c => c.Mode != DigitalPinMode.Input)
            .OrderBy(c => c.ChannelNumber)
            .Select(c => $"DIO{c.ChannelNumber}{(c.Mode == DigitalPinMode.Pwm ? " (PWM)" : "")}"),
        .. AnalogOutputs(device).Where(c => c.OutputVoltage is not null).Select(c => $"analog output {c.ChannelNumber}"),
    ];

    public ConnectedDevices ListConnected() =>
        new(_boards.Registry.Devices.Select(r => ConnectedDeviceInfo.From(r.Key, r.Device)).ToList());

    // ----------------------------------------------------------- introspection

    public DeviceStatus GetStatus(string deviceId) => DeviceStatus.From(deviceId, _boards.RequireConnected(deviceId));

    public ChannelListing ListChannels(string deviceId) =>
        new(deviceId, BoardAccess.Snapshot(_boards.RequireConnected(deviceId)).Select(ChannelInfo.From).ToList());

    // ----------------------------------------------------------- configuration

    /// <summary>
    /// Enables exactly the requested analog input channels (by channel number) and disables the
    /// rest. Configuration is applied through <see cref="IStreamingDevice.EnableChannels"/> /
    /// <see cref="IStreamingDevice.DisableChannel"/>, which recompute the device ADC enable bitmask.
    /// </summary>
    public async Task<ConfigureResult> ConfigureAnalogChannelsAsync(
        string deviceId, int[] enabledChannels, CancellationToken cancellationToken = default)
    {
        _boards.RequireControl();
        var device = _boards.Require(deviceId);

        return await device.RunExclusiveAsync(async ct =>
        {
            // The last point a cancel is honored. Once the mask below goes out, the capability
            // re-read and the rate check after it have to land with it, or a widened channel set
            // is left live under a rate the firmware will not stream at. The re-read is a bounded
            // text exchange, so it is not handed the token: cancelling it part-way would skip the
            // rate check and abandon the exchange with the device's reply still arriving.
            ct.ThrowIfCancellationRequested();

            var analog = BoardAccess.Snapshot(device).Where(c => c.Type == ChannelType.Analog).ToList();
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
                deviceId, BoardAccess.EnabledAnalog(device), device.SampleRateHz, _boards.SampleRateCapHz(device), adjustedFromHz);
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
        var device = _boards.Require(deviceId);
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

            var analog = BoardAccess.Snapshot(device).OfType<AnalogChannel>().ToList();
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
        _boards.RequireControl();
        var device = _boards.Require(deviceId);

        return await device.RunExclusiveAsync(ct =>
        {
            ct.ThrowIfCancellationRequested();

            var digital = BoardAccess.Snapshot(device).Where(c => c.Type == ChannelType.Digital).ToList();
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

        _boards.RequireControl();
        var device = _boards.Require(deviceId);
        var ch = BoardAccess.RequireDigitalChannel(device, channel);

        // The PWM check runs inside the same exclusive section as the write it guards, so no
        // concurrent tool call can toggle PWM between the check and the send (#449) — an outer,
        // unlocked check would leave that race open and could let Core's SDK-oriented exception
        // (naming SetPwmEnabled, not an MCP tool) leak through instead of this guard's message.
        return await device.RunExclusiveAsync(ct =>
        {
            ct.ThrowIfCancellationRequested();
            BoardAccess.RequirePwmDisabled(ch);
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
        _boards.RequireControl();
        var device = _boards.Require(deviceId);
        var ch = BoardAccess.RequireDigitalChannel(device, channel);

        // Value-then-direction is the sequence that must not be split: another tool call landing
        // between them could change the value before the pin drives it. The PWM check runs inside the same exclusive section for the same reason — see SetDigitalDirectionAsync.
        return await device.RunExclusiveAsync(ct =>
        {
            ct.ThrowIfCancellationRequested();
            BoardAccess.RequirePwmDisabled(ch);
            BoardAccess.DriveDigitalOutput(device, ch, high);

            return Task.FromResult(DigitalPinResult.From(deviceId, ch));
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Configures and starts PWM output on a PWM-capable digital channel: duty first, then the
    /// shared frequency when supplied, then enable. The device's PWM frequency is global (one
    /// hardware timer drives all PWM channels).
    /// </summary>
    public async Task<PwmResult> SetPwmOutputAsync(
        string deviceId, int channel, int dutyCyclePercent, int frequencyHz, CancellationToken cancellationToken = default)
    {
        _boards.RequireControl();
        var device = _boards.Require(deviceId);
        var ch = BoardAccess.RequireDigitalChannel(device, channel);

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
        _boards.RequireControl();
        var device = _boards.Require(deviceId);
        var ch = BoardAccess.RequireDigitalChannel(device, channel);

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
        new(deviceId, AnalogOutputs(_boards.RequireConnected(deviceId)).Select(AnalogOutputState.From).ToList());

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
        _boards.RequireControl();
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
        _boards.RequireControl();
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

        _boards.RequireControl();
        var device = _boards.Require(deviceId);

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

            var cap = _boards.SampleRateCapHz(device);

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
        var cap = _boards.SampleRateCapHz(streaming);
        var (newRateHz, adjustedFromHz) = SampleRateCap.Enforce(streaming.SampleRateHz, cap);
        if (adjustedFromHz.HasValue)
        {
            streaming.SampleRateHz = newRateHz;
        }

        return adjustedFromHz;
    }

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
            foreach (var registration in _boards.Registry.Devices)
            {
                try
                {
                    await Captures.StopCaptureOnAsync(registration.Key).ConfigureAwait(false);
                    ISdCardOperations sd = registration.Device;
                    if (sd.IsLoggingToSdCard)
                    {
                        await sd.StopSdCardLoggingAsync().ConfigureAwait(false);
                    }
                }
                catch { /* best effort */ }
            }

            // Clear disconnects and disposes every registered device.
            _boards.Registry.Clear();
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
    /// past <see cref="BoardAccess.Require"/> — which is all of the configuration, digital, PWM and rate
    /// logic — is otherwise reachable only with hardware attached, which is why the whole of
    /// this server's test coverage used to stop at "nothing is connected". Deliberately
    /// <c>internal</c>: the supported way in is <see cref="ConnectAsync"/>, which owns discovery
    /// lookup and the duplicate-device policy this bypasses.
    /// </remarks>
    internal void RegisterConnectedDevice(
        string deviceId, DaqifiStreamingDevice device, IDeviceInfo? foundAs = null) =>
        _boards.Registry.Register(device, foundAs, key: deviceId);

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

    private static IReadOnlyList<int> EnabledDigital(IStreamingDevice device) => BoardAccess.Snapshot(device)
        .Where(c => c.Type == ChannelType.Digital && c.IsEnabled)
        .Select(c => c.ChannelNumber)
        .OrderBy(n => n)
        .ToList();

    private static IReadOnlyList<IAnalogOutputChannel> AnalogOutputs(IStreamingDevice device) => BoardAccess.Snapshot(device)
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
    /// have identified themselves as something without analog outputs: a Nyquist 1 or 2, or a custom
    /// board whose description has none.
    /// </remarks>
    private DaqifiStreamingDevice RequireAnalogOutput(string deviceId)
    {
        var device = _boards.Require(deviceId);

        if (!device.Supports(DeviceFeature.AnalogOutput))
        {
            throw new InvalidOperationException(
                $"Device '{deviceId}' has no analog outputs. Of the Nyquist boards only the Nyquist 3 has them "
                + $"(DAC), and this device reports itself as {device.Metadata.ProductName}. Use "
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
            var id = MintId(info.ConnectionType, BoardAccess.KnownSerialNumber(info.SerialNumber) ?? fallback);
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

    /// <summary>Where a device was found: its port, or its IP address.</summary>
    internal static string? Address(IDeviceInfo info) => info.ConnectionType switch
    {
        ConnectionType.Serial => info.PortName,
        ConnectionType.Wifi => info.IpAddress?.ToString(),
        _ => null,
    };
}
