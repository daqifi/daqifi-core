using Daqifi.Core.Communication.Consumers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Tests.TestSupport;
using System.Net;
using System.Net.Sockets;

namespace Daqifi.Core.Tests.Communication.Transport;

/// <summary>
/// Issue #382 for the TCP transport: an unexpected drop must raise <c>StatusChanged(false)</c> —
/// which is what makes <see cref="DeviceState.Lost"/> reachable — while an intentional
/// disconnect must stay an ordinary disconnect. Driven end to end over a real loopback socket
/// with a real reader loop, so the whole feedback path is exercised.
/// </summary>
public class TcpStreamTransportDropDetectionTests
{
    [Fact]
    public async Task WhenThePeerClosesTheConnection_TransportReportsTheDrop()
    {
        using var listener = new LoopbackListener();
        using var transport = new TcpStreamTransport(IPAddress.Loopback, listener.Port);

        var drops = new List<TransportStatusEventArgs>();
        var dropped = new ManualResetEventSlim(false);
        transport.StatusChanged += (_, e) =>
        {
            if (e.IsConnected)
            {
                return;
            }

            lock (drops)
            {
                drops.Add(e);
            }

            dropped.Set();
        };

        await transport.ConnectAsync();
        using var server = listener.AcceptOne();

        using var consumer = new StreamMessageConsumer<string>(
            transport.Stream, new LineBasedMessageParser(), healthSink: transport);
        var errors = new List<Exception>();
        consumer.ErrorOccurred += (_, e) => errors.Add(e.Error);
        consumer.Start();

        // The peer goes away. The reader loop is the only thing that can notice.
        server.Close();

        Assert.True(dropped.Wait(TimeSpan.FromSeconds(10)), "the transport never reported the drop");
        Assert.False(transport.IsConnected);

        TransportStatusEventArgs drop;
        lock (drops)
        {
            drop = Assert.Single(drops);
        }

        Assert.IsType<TransportNotConnectedException>(drop.Error);

        // No Disconnect or Stop. The reader must retire on its own after the peer's FIN.
        WaitUntil.That(() => !consumer.IsRunning, "reader kept polling a closed socket", TimeSpan.FromSeconds(15));
        Assert.IsType<EndOfStreamException>(Assert.Single(errors));
    }

    [Fact]
    public async Task AnOldReader_SeeingACloseAfterTheNextConnect_LeavesTheNewConnectionAlone()
    {
        using var listener = new LoopbackListener();
        using var transport = new TcpStreamTransport(IPAddress.Loopback, listener.Port);
        await transport.ConnectAsync();
        using var first = listener.AcceptOne();
        using var oldReader = new StreamMessageConsumer<string>(
            transport.Stream, new LineBasedMessageParser(), healthSink: transport);

        await transport.DisconnectAsync();
        await transport.ConnectAsync();
        using var next = listener.AcceptOne();
        using var reader = new StreamMessageConsumer<string>(
            transport.Stream, new LineBasedMessageParser(), healthSink: transport);
        using var delivered = new ManualResetEventSlim();
        reader.MessageReceived += (_, _) => delivered.Set();
        reader.Start();

        // An old reader can return from a stalled call after the transport reopens.
        // Run the readability check on exactly that old, disposed handle.
        oldReader.Start();
        WaitUntil.That(() => !oldReader.IsRunning || !transport.IsConnected,
            "old reader did not finish", TimeSpan.FromSeconds(15));
        Assert.True(transport.IsConnected);
        next.GetStream().Write("reply\r\n"u8);
        Assert.True(delivered.Wait(TimeSpan.FromSeconds(15)), "replacement reader did not receive data");
    }

    [Fact]
    public async Task WhenDisconnectedIntentionally_TransportReportsAnOrdinaryDisconnect()
    {
        using var listener = new LoopbackListener();
        using var transport = new TcpStreamTransport(IPAddress.Loopback, listener.Port);

        var drops = new List<TransportStatusEventArgs>();
        transport.StatusChanged += (_, e) =>
        {
            if (e.IsConnected)
            {
                return;
            }

            lock (drops)
            {
                drops.Add(e);
            }
        };

        await transport.ConnectAsync();
        using var server = listener.AcceptOne();

        using var consumer = new StreamMessageConsumer<string>(
            transport.Stream, new LineBasedMessageParser(), healthSink: transport);
        var readerFaults = 0;
        consumer.ErrorOccurred += (_, _) => Interlocked.Increment(ref readerFaults);
        consumer.Start();

        await transport.DisconnectAsync();

        // Leave the reader active during teardown. The disarmed watchdog must ignore
        // the terminal signal and the reader must exit without an explicit Stop.
        WaitUntil.That(() => !consumer.IsRunning, "the reader never retired after disconnect");
        Assert.Equal(0, Volatile.Read(ref readerFaults));

        lock (drops)
        {
            var status = Assert.Single(drops);
            Assert.Null(status.Error);
        }
    }

    [Fact]
    public void DeviceOverTcp_WhenThePeerDisappears_ReportsConnectionLost()
    {
        // The acceptance criterion end to end: a real transport, a real device, an unexpected
        // drop, and DeviceState.Lost coming out the other side.
        using var listener = new LoopbackListener();
        var transport = new TcpStreamTransport(IPAddress.Loopback, listener.Port);
        using var device = new DaqifiDevice("Loopback Device", transport);

        var lost = new ManualResetEventSlim(false);
        var statuses = new List<DeviceState>();
        device.StateChanged += (_, e) =>
        {
            lock (statuses)
            {
                statuses.Add(e.CurrentState);
            }

            if (e.CurrentState == DeviceState.Lost)
            {
                lost.Set();
            }
        };

        device.Connect();
        using var server = listener.AcceptOne();
        Assert.Equal(DeviceState.Connected, device.State);

        server.Close();

        Assert.True(lost.Wait(TimeSpan.FromSeconds(10)), "the device never reported DeviceState.Lost");
        Assert.Equal(DeviceState.Lost, device.State);
        Assert.False(device.IsConnected);
    }

    [Fact]
    public void DeviceOverTcp_WhenDisconnectedIntentionally_ReportsDisconnectedNotLost()
    {
        using var listener = new LoopbackListener();
        var transport = new TcpStreamTransport(IPAddress.Loopback, listener.Port);
        using var device = new DaqifiDevice("Loopback Device", transport);

        device.Connect();
        using var server = listener.AcceptOne();
        Assert.Equal(DeviceState.Connected, device.State);

        var statuses = new List<DeviceState>();
        device.StateChanged += (_, e) =>
        {
            lock (statuses)
            {
                statuses.Add(e.CurrentState);
            }
        };

        device.Disconnect();

        // Disconnect has raised Disconnected by the time it returns, so waiting for that would
        // observe nothing. The claim is that no Lost follows, and in the passing case nothing
        // positive marks that: the device has already stopped its reader. Give any lingering
        // reader-loop failure the window this test has always allowed to be (wrongly) escalated.
        WaitUntil.HoldsFor(
            () =>
            {
                lock (statuses)
                {
                    return !statuses.Contains(DeviceState.Lost);
                }
            },
            "an intentional disconnect was reported as DeviceState.Lost",
            TimeSpan.FromMilliseconds(500));

        lock (statuses)
        {
            Assert.DoesNotContain(DeviceState.Lost, statuses);
            Assert.Contains(DeviceState.Disconnected, statuses);
        }

        Assert.Equal(DeviceState.Disconnected, device.State);
    }

    /// <summary>
    /// A loopback TCP listener on an OS-assigned port, so these tests never collide with each
    /// other or with anything else on the machine.
    /// </summary>
    private sealed class LoopbackListener : IDisposable
    {
        private readonly TcpListener _listener;

        public LoopbackListener()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        public int Port { get; }

        public TcpClient AcceptOne() => _listener.AcceptTcpClient();

        public void Dispose() => _listener.Stop();
    }
}
