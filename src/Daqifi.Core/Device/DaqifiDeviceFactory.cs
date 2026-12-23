using System.Globalization;
using System.Net;
using System.Threading.Channels;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device.Discovery;

namespace Daqifi.Core.Device;

/// <summary>
/// Default baud rate for serial connections.
/// </summary>
internal static class SerialDefaults
{
    public const int BaudRate = 9600;
}

/// <summary>
/// Factory class for creating and connecting to DAQiFi devices with a simplified API.
/// Provides a single-call connection interface that handles transport creation, connection,
/// and device initialization.
/// </summary>
public static class DaqifiDeviceFactory
{
    /// <summary>
    /// The firmware-default TCP data port DAQiFi devices listen on for streaming connections.
    /// </summary>
    /// <remarks>
    /// Discovery normally reports each device's actual data port via the UDP-30303 broadcast
    /// (<c>IDeviceInfo.Port</c>), so prefer that when available. For a manually-entered IP address that
    /// never answered the broadcast, resolve the real port with
    /// <see cref="Discovery.WifiDeviceFinder.ProbeTcpDataPortAsync(IPAddress, System.TimeSpan, System.Threading.CancellationToken)"/>
    /// and fall back to this constant only when the probe returns <c>null</c>. Use it instead of a
    /// hardcoded literal so a single place documents the default.
    /// </remarks>
    public const int DefaultTcpDataPort = 9760;

    /// <summary>
    /// Connects to a DAQiFi device over TCP asynchronously using a hostname.
    /// </summary>
    /// <param name="host">The hostname or IP address string to connect to.</param>
    /// <param name="port">The TCP port to connect to.</param>
    /// <param name="options">Optional connection options. If null, uses default options.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>A connected and optionally initialized <see cref="DaqifiStreamingDevice"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when host is null or empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when port is not between 1 and 65535.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is cancelled.</exception>
    public static async Task<DaqifiStreamingDevice> ConnectTcpAsync(
        string host,
        int port,
        DeviceConnectionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new ArgumentNullException(nameof(host), "Host cannot be null or empty.");
        }

        ValidatePort(port);

        cancellationToken.ThrowIfCancellationRequested();

        var effectiveOptions = options ?? DeviceConnectionOptions.Default;
        var transport = new TcpStreamTransport(host, port);

        return await ConnectWithTransportAsync(transport, effectiveOptions, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Connects to a DAQiFi device over TCP asynchronously using an IP address.
    /// </summary>
    /// <param name="ipAddress">The IP address to connect to.</param>
    /// <param name="port">The TCP port to connect to.</param>
    /// <param name="options">Optional connection options. If null, uses default options.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>A connected and optionally initialized <see cref="DaqifiStreamingDevice"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when ipAddress is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when port is not between 1 and 65535.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is cancelled.</exception>
    public static async Task<DaqifiStreamingDevice> ConnectTcpAsync(
        IPAddress ipAddress,
        int port,
        DeviceConnectionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (ipAddress == null)
        {
            throw new ArgumentNullException(nameof(ipAddress));
        }

        ValidatePort(port);

        cancellationToken.ThrowIfCancellationRequested();

        var effectiveOptions = options ?? DeviceConnectionOptions.Default;
        var transport = new TcpStreamTransport(ipAddress, port);

        return await ConnectWithTransportAsync(transport, effectiveOptions, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Connects to a DAQiFi device over a serial port asynchronously using the default baud rate (9600).
    /// </summary>
    /// <param name="portName">The name of the serial port (e.g., "COM3", "/dev/ttyUSB0").</param>
    /// <param name="options">Optional connection options. If null, uses default options.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>A connected and optionally initialized <see cref="DaqifiStreamingDevice"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when portName is null or empty.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is cancelled.</exception>
    public static Task<DaqifiStreamingDevice> ConnectSerialAsync(
        string portName,
        DeviceConnectionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return ConnectSerialAsync(portName, SerialDefaults.BaudRate, options, cancellationToken);
    }

    /// <summary>
    /// Connects to a DAQiFi device over a serial port asynchronously with a specified baud rate.
    /// </summary>
    /// <param name="portName">The name of the serial port (e.g., "COM3", "/dev/ttyUSB0").</param>
    /// <param name="baudRate">The baud rate for the serial connection.</param>
    /// <param name="options">Optional connection options. If null, uses default options.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>A connected and optionally initialized <see cref="DaqifiStreamingDevice"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when portName is null or empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when baudRate is less than or equal to zero.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is cancelled.</exception>
    public static async Task<DaqifiStreamingDevice> ConnectSerialAsync(
        string portName,
        int baudRate,
        DeviceConnectionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (portName == null)
        {
            throw new ArgumentNullException(nameof(portName));
        }

        if (string.IsNullOrWhiteSpace(portName))
        {
            throw new ArgumentException("Port name cannot be empty or whitespace.", nameof(portName));
        }

        if (baudRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(baudRate), baudRate, "Baud rate must be greater than zero.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        var effectiveOptions = options ?? DeviceConnectionOptions.Default;
        var transport = new SerialStreamTransport(portName, new SerialTransportOptions { BaudRate = baudRate });

        return await ConnectWithTransportAsync(transport, effectiveOptions, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Connects to a DAQiFi device asynchronously using device discovery information.
    /// </summary>
    /// <param name="deviceInfo">The device information from discovery.</param>
    /// <param name="options">Optional connection options. If null, uses default options.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>A connected and optionally initialized <see cref="DaqifiStreamingDevice"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when deviceInfo is null.</exception>
    /// <exception cref="ArgumentException">Thrown when deviceInfo is missing required fields (IpAddress or Port for WiFi connections).</exception>
    /// <exception cref="NotSupportedException">Thrown when the connection type is not supported (e.g., Serial, HID).</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is cancelled.</exception>
    public static async Task<DaqifiStreamingDevice> ConnectFromDeviceInfoAsync(
        IDeviceInfo deviceInfo,
        DeviceConnectionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (deviceInfo == null)
        {
            throw new ArgumentNullException(nameof(deviceInfo));
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Handle connection type
        switch (deviceInfo.ConnectionType)
        {
            case ConnectionType.Wifi:
                return await ConnectWifiDeviceAsync(deviceInfo, options, cancellationToken)
                    .ConfigureAwait(false);

            case ConnectionType.Serial:
                return await ConnectSerialDeviceAsync(deviceInfo, options, cancellationToken)
                    .ConfigureAwait(false);

            case ConnectionType.Hid:
                throw new NotSupportedException(
                    "HID device connections are not supported by the factory. " +
                    "HID is only used for bootloader mode.");

            default:
                throw new NotSupportedException(
                    $"Connection type '{deviceInfo.ConnectionType}' is not supported.");
        }
    }

    /// <summary>
    /// Discovers DAQiFi devices across all transports (WiFi + serial) concurrently and connects to
    /// the first match — the one-call "find any DAQiFi and connect" path.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The first match is the first device to answer. Discovery then stops: the other transports are
    /// cancelled, and the connection starts when the discovery pass has ended. When several boards
    /// match, or one board is reachable on both USB and WiFi, which one answers first can differ from
    /// call to call. Use <paramref name="filter"/> to choose the board or the transport.
    /// </para>
    /// <para>
    /// If <see cref="DeviceConnectionOptions.ExpectedSerialNumber"/> is set, a device that reports a
    /// different serial number does not end discovery. It is used only if the pass finds no better
    /// match, and initialization then rejects it with <see cref="DeviceIdentityMismatchException"/>.
    /// </para>
    /// <para>
    /// One device is tried. If the connection fails, its exception is thrown.
    /// </para>
    /// </remarks>
    /// <param name="filter">
    /// Optional predicate to select among discovered devices (e.g. by serial number or transport).
    /// When null, the first discovered device is used. It is called while discovery runs, for one
    /// device at a time. An exception it throws ends the call.
    /// </param>
    /// <param name="timeout">
    /// How long to wait for a match. Defaults to 5 seconds when null.
    /// </param>
    /// <param name="options">Optional connection options passed through to the connect step.</param>
    /// <param name="finder">
    /// Optional finder to discover with (e.g. a serial-only finder, or a preconfigured
    /// <see cref="Discovery.AllTransportsDeviceFinder"/>). When null, a default all-transports finder
    /// is created and disposed internally.
    /// </param>
    /// <param name="cancellationToken">A cancellation token to cancel discovery and connection.</param>
    /// <returns>A connected and optionally initialized <see cref="DaqifiStreamingDevice"/>.</returns>
    /// <exception cref="InvalidOperationException">Thrown when no matching device is discovered.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the caller cancels the operation.</exception>
    public static async Task<DaqifiStreamingDevice> DiscoverAndConnectAsync(
        Func<IDeviceInfo, bool>? filter = null,
        TimeSpan? timeout = null,
        DeviceConnectionOptions? options = null,
        IDeviceFinder? finder = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var ownsFinder = finder == null;
        var actualFinder = finder ?? Discovery.AllTransportsDeviceFinder.CreateDefault();
        try
        {
            var selected = await FindFirstMatchAsync(
                    actualFinder,
                    filter,
                    options?.ExpectedSerialNumber,
                    timeout ?? TimeSpan.FromSeconds(5),
                    cancellationToken)
                .ConfigureAwait(false);

            if (selected == null)
            {
                throw new InvalidOperationException(
                    "No matching DAQiFi device was discovered on any transport within the timeout.");
            }

            return await ConnectFromDeviceInfoAsync(selected, options, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (ownsFinder)
            {
                actualFinder.Dispose();
            }
        }
    }

    /// <summary>
    /// Runs one discovery pass and ends it at the first device that matches. The pass has ended,
    /// whichever way, before this returns or throws, so no finder still works beside the connection.
    /// </summary>
    /// <returns>The match, or null when the pass found none.</returns>
    private static async Task<IDeviceInfo?> FindFirstMatchAsync(
        IDeviceFinder finder,
        Func<IDeviceInfo, bool>? filter,
        ulong? expectedSerialNumber,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        // The caller's filter runs here and not in the event handler, where a finder can hold a lock,
        // raise events in parallel, and swallow what the filter throws. It sees each device once.
        var verdicts = new Dictionary<IDeviceInfo, bool>(ReferenceEqualityComparer.Instance);
        bool PassesFilter(IDeviceInfo device)
        {
            if (!verdicts.TryGetValue(device, out var passes))
            {
                passes = filter == null || filter(device);
                verdicts[device] = passes;
            }

            return passes;
        }

        bool IsMatch(IDeviceInfo device)
            => PassesFilter(device) && !IsKnownToBeAnotherBoard(device, expectedSerialNumber);

        using var passCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var found = System.Threading.Channels.Channel.CreateUnbounded<IDeviceInfo>();
        var pass = DiscoverIntoAsync(finder, found.Writer, timeout, passCts.Token);
        IDeviceInfo? match = null;
        try
        {
            await foreach (var device in found.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsMatch(device))
                {
                    match = device;
                    break;
                }
            }
        }
        finally
        {
            // Does nothing to a pass that has already ended. How the pass ended is looked at below;
            // here it must not replace what the caller's filter threw.
            await passCts.CancelAsync().ConfigureAwait(false);
            await ((Task)pass).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        cancellationToken.ThrowIfCancellationRequested();

        // A pass that was stopped here ends as cancelled, by the contract of IDeviceFinder, whatever
        // the stop broke under it. So a fault is a failed discovery, even if it had announced a match.
        if (match != null && !pass.IsFaulted)
        {
            return match;
        }

        // The list can hold what no event announced: a finder may raise none, and a finder that merges
        // two reports of one board announces the first and lists the other.
        var devices = await pass.ConfigureAwait(false);
        return devices.FirstOrDefault(IsMatch) ?? devices.FirstOrDefault(PassesFilter);
    }

    // Marks the pass that called a finder. It flows with the call, so an event that a shared finder
    // raises for another caller, or late, for an earlier pass, is told apart from one of this pass.
    private static readonly AsyncLocal<object?> DiscoveringPass = new();

    /// <summary>
    /// Runs one discovery pass that also writes each device to <paramref name="found"/> as the finder
    /// announces it, and completes <paramref name="found"/> when the pass ends.
    /// </summary>
    private static async Task<IReadOnlyList<IDeviceInfo>> DiscoverIntoAsync(
        IDeviceFinder finder,
        ChannelWriter<IDeviceInfo> found,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        DiscoveringPass.Value = found;

        void OnDeviceDiscovered(object? sender, DeviceDiscoveredEventArgs e)
        {
            if (ReferenceEquals(DiscoveringPass.Value, found))
            {
                found.TryWrite(e.DeviceInfo);
            }
        }

        try
        {
            finder.DeviceDiscovered += OnDeviceDiscovered;
            return await finder.DiscoverAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            finder.DeviceDiscovered -= OnDeviceDiscovered;
            found.Complete();
        }
    }

    /// <summary>
    /// Whether <paramref name="device"/> reports a serial number other than the one expected. A device
    /// that reports none can still be the expected board, which initialization then finds out.
    /// </summary>
    private static bool IsKnownToBeAnotherBoard(IDeviceInfo device, ulong? expectedSerialNumber)
        => expectedSerialNumber is { } expected
           && ulong.TryParse(device.SerialNumber, NumberStyles.None, CultureInfo.InvariantCulture, out var reported)
           && reported != 0
           && reported != expected;

    /// <summary>
    /// Copies <paramref name="options"/> and, when the caller left
    /// <see cref="DeviceConnectionOptions.DeviceName"/> at its default, substitutes
    /// <paramref name="discoveredName"/>. Direct TCP and serial connect pass the caller's
    /// instance through; discovery connect is the only path that clones, so every settable
    /// property is copied here. A property added to <see cref="DeviceConnectionOptions"/>
    /// has to be copied in this one place or discovery connect drops it.
    /// </summary>
    private static DeviceConnectionOptions CopyOptionsWithNameOverride(
        DeviceConnectionOptions? options,
        string? discoveredName)
    {
        var effectiveOptions = options ?? DeviceConnectionOptions.Default;

        // Use the device name from the discovery info if not overridden in options.
        var deviceName = effectiveOptions.DeviceName == DeviceConnectionOptions.Default.DeviceName
            && !string.IsNullOrWhiteSpace(discoveredName)
            ? discoveredName
            : effectiveOptions.DeviceName;

        return new DeviceConnectionOptions
        {
            DeviceName = deviceName,
            ConnectionRetry = effectiveOptions.ConnectionRetry,
            InitializeDevice = effectiveOptions.InitializeDevice,
            ExpectedSerialNumber = effectiveOptions.ExpectedSerialNumber,
            ChannelPopulationTimeout = effectiveOptions.ChannelPopulationTimeout,
            PreserveActiveStream = effectiveOptions.PreserveActiveStream,
            ConsoleKeepAliveInterval = effectiveOptions.ConsoleKeepAliveInterval,
            Logger = effectiveOptions.Logger
        };
    }

    /// <summary>
    /// Connects to a WiFi device using the provided device info.
    /// </summary>
    private static async Task<DaqifiStreamingDevice> ConnectWifiDeviceAsync(
        IDeviceInfo deviceInfo,
        DeviceConnectionOptions? options,
        CancellationToken cancellationToken)
    {
        if (deviceInfo.IpAddress == null)
        {
            throw new ArgumentException(
                "DeviceInfo must have an IpAddress for WiFi connections.",
                nameof(deviceInfo));
        }

        if (!deviceInfo.Port.HasValue)
        {
            throw new ArgumentException(
                "DeviceInfo must have a Port for WiFi connections.",
                nameof(deviceInfo));
        }

        ValidatePort(deviceInfo.Port.Value);

        var modifiedOptions = CopyOptionsWithNameOverride(options, deviceInfo.Name);

        // Honor LocalInterfaceAddress so multi-homed hosts egress on the NIC that
        // discovered the device, not whichever NIC the OS routing table prefers.
        var transport = new TcpStreamTransport(
            deviceInfo.IpAddress,
            deviceInfo.Port.Value,
            deviceInfo.LocalInterfaceAddress);

        return await ConnectWithTransportAsync(transport, modifiedOptions, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Connects to a serial device using the provided device info.
    /// </summary>
    private static async Task<DaqifiStreamingDevice> ConnectSerialDeviceAsync(
        IDeviceInfo deviceInfo,
        DeviceConnectionOptions? options,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(deviceInfo.PortName))
        {
            throw new ArgumentException(
                "DeviceInfo must have a PortName for Serial connections.",
                nameof(deviceInfo));
        }

        var modifiedOptions = CopyOptionsWithNameOverride(options, deviceInfo.Name);

        return await ConnectSerialAsync(
            deviceInfo.PortName,
            modifiedOptions,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Validates that a port number is within the valid TCP port range.
    /// </summary>
    /// <param name="port">The port number to validate.</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when port is not between 1 and 65535.</exception>
    private static void ValidatePort(int port)
    {
        if (port < 1 || port > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "Port must be between 1 and 65535.");
        }
    }

    /// <summary>
    /// Builds the device for an already-connected transport. A TCP transport gets a
    /// <see cref="NetworkStreamingDevice"/>, which implements <see cref="INetworkAddressedDevice"/>
    /// with the address the transport reached; any other transport gets a plain
    /// <see cref="DaqifiStreamingDevice"/>, which does not claim a network address (issue #616).
    /// </summary>
    internal static DaqifiStreamingDevice CreateDevice(IStreamTransport transport, DeviceConnectionOptions options)
    {
        return transport is TcpStreamTransport tcp
            ? new NetworkStreamingDevice(options.DeviceName, tcp, options.Logger)
                { ExpectedSerialNumber = options.ExpectedSerialNumber }
            : new DaqifiStreamingDevice(options.DeviceName, transport, options.Logger)
                { ExpectedSerialNumber = options.ExpectedSerialNumber };
    }

    /// <summary>
    /// Internal method that handles the actual connection logic with a transport.
    /// </summary>
    private static async Task<DaqifiStreamingDevice> ConnectWithTransportAsync(
        IStreamTransport transport,
        DeviceConnectionOptions options,
        CancellationToken cancellationToken)
    {
        DaqifiStreamingDevice? device = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Step 1: Connect the transport. The token goes all the way down now, so a caller who
            // gives up mid-dial stops the attempt instead of waiting out the retry loop (#341).
            await transport.ConnectAsync(options.ConnectionRetry, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            // Step 2: Create the device with the transport
            // Note: Once created, the device owns the transport and will dispose it
            device = CreateDevice(transport, options);

            // Read by InitializeAsync below; set before Connect so it is never observed
            // half-applied.
            device.PreserveActiveStream = options.PreserveActiveStream;

            // Also before Connect: the session's keep-alive starts with the interval it finds.
            if (options.ConsoleKeepAliveInterval is { } keepAliveInterval)
            {
                device.ConsoleKeepAliveInterval = keepAliveInterval;
            }

            // Step 3: Connect the device (starts message producers/consumers)
            await device.ConnectAsync(cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            // Step 4: Initialize the device if requested
            if (options.InitializeDevice)
            {
                await device.InitializeAsync(options.ChannelPopulationTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }

            return device;
        }
        catch
        {
            // Clean up on failure
            // If device was created, it owns the transport and will dispose it
            if (device != null)
            {
                await device.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                // Device was not created, so we must dispose the transport
                transport.Dispose();
            }
            throw;
        }
    }
}
