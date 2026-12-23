using System.IO.Ports;
using System.Net;
using System.Net.Sockets;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// A device learns that its link dropped only from its own handler of the transport's
/// <see cref="IStreamTransport.StatusChanged"/>. An application handler of the same event that throws
/// must not keep that from it, whichever of the two subscribed first (issue #1304).
/// </summary>
public class TransportStatusHandlerIsolationTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATcpDrop_WithAThrowingHandler_StillLosesTheDeviceAndStartsTheReconnect(bool subscribedBeforeTheDevice)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var transport = new TcpStreamTransport(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);

        await AssertALossReachesTheDeviceAsync(transport, () => DropTheLink(transport), subscribedBeforeTheDevice);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASerialDrop_WithAThrowingHandler_StillLosesTheDeviceAndStartsTheReconnect(bool subscribedBeforeTheDevice)
    {
        using var serial = new SerialStreamTransport("/dev/ttyTest1304", new SerialTransportOptions { LivenessCheckInterval = TimeSpan.Zero });
        serial.SetSerialPortForTesting(new SerialPort());
        serial.StartDropDetection();
        using var transport = new OpenSerialTransport(serial);

        await AssertALossReachesTheDeviceAsync(transport, () => DropTheLink(serial), subscribedBeforeTheDevice);
    }

    /// <summary>
    /// An application that closes the transport itself, rather than through its device, tells the
    /// device through the same event (issue #1315).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATcpTransportClosedByTheApp_WithAThrowingHandler_StillLosesTheDevice(bool subscribedBeforeTheDevice)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var transport = new TcpStreamTransport(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);

        await AssertALossReachesTheDeviceAsync(
            transport, () => transport.DisconnectAsync().GetAwaiter().GetResult(), subscribedBeforeTheDevice);
    }

    /// <inheritdoc cref="ATcpTransportClosedByTheApp_WithAThrowingHandler_StillLosesTheDevice"/>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASerialTransportClosedByTheApp_WithAThrowingHandler_StillLosesTheDevice(bool subscribedBeforeTheDevice)
    {
        using var serial = new SerialStreamTransport("/dev/ttyTest1315", new SerialTransportOptions { LivenessCheckInterval = TimeSpan.Zero });
        serial.SetSerialPortForTesting(new SerialPort());
        using var transport = new OpenSerialTransport(serial);

        await AssertALossReachesTheDeviceAsync(
            transport, () => serial.DisconnectAsync().GetAwaiter().GetResult(), subscribedBeforeTheDevice);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADeviceDisconnect_WithAThrowingHandler_Completes(bool sync)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var transport = new TcpStreamTransport(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        transport.StatusChanged += ThrowOnDisconnect;
        using var device = new DaqifiDevice("Device", transport);
        await device.ConnectAsync();

        if (sync)
        {
            device.Disconnect();
        }
        else
        {
            await device.DisconnectAsync();
        }

        Assert.Equal(DeviceState.Disconnected, device.State);
    }

    [Fact]
    public async Task ADrop_ReachesEveryHandlerOnce_WhenEachOfThemThrows()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var transport = new TcpStreamTransport(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        await transport.ConnectAsync();
        var called = new List<string>();
        transport.StatusChanged += (_, _) => Fail("first");
        transport.StatusChanged += (_, _) => Fail("second");

        DropTheLink(transport);

        Assert.Equal(["first", "second"], called);

        void Fail(string handler)
        {
            called.Add(handler);
            throw new InvalidOperationException("the calling thread cannot access this object");
        }
    }

    /// <param name="transport">What the device is built on.</param>
    /// <param name="loseTheLink">Ends the connection behind the device's back.</param>
    /// <param name="subscribedBeforeTheDevice">Whether the throwing handler comes before the device's.</param>
    private static async Task AssertALossReachesTheDeviceAsync(
        IStreamTransport transport, Action loseTheLink, bool subscribedBeforeTheDevice)
    {
        if (subscribedBeforeTheDevice)
        {
            transport.StatusChanged += ThrowOnDisconnect;
        }

        using var device = new DaqifiDevice("Device", transport)
        {
            ReconnectOptions = new ReconnectOptions { Enabled = true, InitialDelay = TimeSpan.FromMilliseconds(1) }
        };

        if (!subscribedBeforeTheDevice)
        {
            transport.StatusChanged += ThrowOnDisconnect;
        }

        await device.ConnectAsync();
        var states = new List<DeviceState>();
        var reconnecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.StateChanged += (_, e) =>
        {
            lock (states)
            {
                states.Add(e.CurrentState);
            }
        };
        device.ReconnectAttempt += (_, _) => reconnecting.TrySetResult();

        loseTheLink();

        // Announced on this thread, so it is the first change recorded whatever the reconnect does.
        lock (states)
        {
            Assert.Equal(DeviceState.Lost, states.FirstOrDefault());
        }

        await reconnecting.Task.WaitAsync(Budget);
    }

    private static void DropTheLink(ITransportHealthSink link)
    {
        for (var i = 0; i < TransportConnectionWatchdog.ConsecutiveFaultThreshold; i++)
        {
            link.ReportIoFault(new IOException("device gone"));
        }
    }

    private static void ThrowOnDisconnect(object? sender, TransportStatusEventArgs e)
    {
        if (!e.IsConnected)
        {
            throw new InvalidOperationException("the calling thread cannot access this object");
        }
    }

    /// <summary>
    /// Lets a device connect without a port. Handlers go straight to the real serial transport, so
    /// its drop path is what runs.
    /// </summary>
    private sealed class OpenSerialTransport : IStreamTransport
    {
        private readonly SerialStreamTransport _serial;

        public OpenSerialTransport(SerialStreamTransport serial)
        {
            _serial = serial;

            // The first handler, so the port reads closed before the others hear of the drop.
            serial.StatusChanged += (_, e) => IsConnected = e.IsConnected;
        }

        public event EventHandler<TransportStatusEventArgs>? StatusChanged
        {
            add => _serial.StatusChanged += value;
            remove => _serial.StatusChanged -= value;
        }

        public Stream Stream { get; } = new MemoryStream();

        public bool IsConnected { get; private set; } = true;

        public bool IsUsbConnection => true;

        public string ConnectionInfo => _serial.ConnectionInfo;

        public Task ConnectAsync(ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose()
        {
        }
    }
}
