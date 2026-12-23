using System.Net;
using System.Net.Sockets;
using Daqifi.Core.Communication.Transport;

namespace Daqifi.Core.Tests.Communication.Transport;

/// <summary>
/// An application handler of <see cref="IStreamTransport.StatusChanged"/> that throws on
/// <c>IsConnected == false</c> must neither end a connect's retries, nor replace the error the connect
/// failed with, nor keep a disconnect from the other handlers (issue #1315). One that throws on
/// <c>IsConnected == true</c> still fails the connect (#494).
/// </summary>
public class ConnectStatusSubscriberIsolationTests
{
    [Theory]
    [InlineData(Link.Tcp)]
    [InlineData(Link.Serial)]
    public async Task ConnectAsync_WhenAHandlerThrowsOnAFailedAttempt_StillRetries(Link link)
    {
        using var rig = new Rig(link, failingDials: 1);
        rig.Transport.StatusChanged += ThrowOnDisconnected;
        var seen = rig.RecordStatus();

        await rig.Transport.ConnectAsync(TwoAttempts);

        Assert.Equal(2, rig.Dials);
        Assert.Equal([false, true], seen);
    }

    [Theory]
    [InlineData(Link.Tcp)]
    [InlineData(Link.Serial)]
    public async Task ConnectAsync_WhenAHandlerThrowsOnEveryFailedAttempt_ThrowsTheLastAttemptsError(Link link)
    {
        using var rig = new Rig(link, failingDials: int.MaxValue);
        rig.Transport.StatusChanged += ThrowOnDisconnected;
        var seen = rig.RecordStatus();

        var error = await Assert.ThrowsAnyAsync<Exception>(() => rig.Transport.ConnectAsync(TwoAttempts));

        Assert.Equal("dial 2 failed", error.GetBaseException().Message);
        Assert.Equal(2, rig.Dials);
        Assert.Equal([false, false], seen);
    }

    [Theory]
    [InlineData(Link.Tcp)]
    [InlineData(Link.Serial)]
    public async Task ConnectAsync_WhenAHandlerThrowsAndTheConnectIsCancelled_ThrowsTheCancellation(Link link)
    {
        using var cancellation = new CancellationTokenSource();
        using var rig = new Rig(link, failingDials: int.MaxValue) { OnDial = cancellation.Cancel };
        rig.Transport.StatusChanged += ThrowOnDisconnected;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => rig.Transport.ConnectAsync(TwoAttempts, cancellation.Token));

        Assert.Equal(1, rig.Dials);
    }

    [Theory]
    [InlineData(Link.Tcp)]
    [InlineData(Link.Serial)]
    public async Task ConnectAsync_WhenAHandlerThrowsOnTheConnect_FailsWithThatErrorAndLetsGoOfTheConnection(Link link)
    {
        using var rig = new Rig(link, failingDials: 0);
        rig.Transport.StatusChanged += (_, e) =>
            throw new InvalidOperationException(e.IsConnected ? "on connected" : "on disconnected");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => rig.Transport.ConnectAsync(ConnectionRetryOptions.NoRetry));

        Assert.Equal("on connected", error.Message);
        Assert.False(rig.Transport.IsConnected);
        Assert.True(rig.HasLetGo);
    }

    [Theory]
    [InlineData(Link.Tcp)]
    [InlineData(Link.Serial)]
    public async Task DisconnectAsync_WhenAHandlerThrows_CallsTheOthersAndCompletes(Link link)
    {
        using var rig = new Rig(link, failingDials: 0);
        await rig.Transport.ConnectAsync();
        rig.Transport.StatusChanged += ThrowOnDisconnected;
        var seen = rig.RecordStatus();

        await rig.Transport.DisconnectAsync();

        Assert.Equal([false], seen);
        Assert.False(rig.Transport.IsConnected);
    }

    private static ConnectionRetryOptions TwoAttempts => new()
    {
        Enabled = true,
        MaximumAttempts = 2,
        InitialDelay = TimeSpan.Zero
    };

    private static void ThrowOnDisconnected(object? sender, TransportStatusEventArgs e)
    {
        if (!e.IsConnected)
        {
            throw new InvalidOperationException("the calling thread cannot access this object");
        }
    }

    public enum Link
    {
        Tcp,
        Serial
    }

    /// <summary>
    /// A shipped transport whose first dials fail. TCP then connects to a listener of its own; the
    /// serial one goes through every step but the open, so no port is needed.
    /// </summary>
    private sealed class Rig : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly int _failingDials;
        private readonly Func<bool> _hasLetGo;
        private bool _portDisposed;

        public Rig(Link link, int failingDials)
        {
            _failingDials = failingDials;
            if (link == Link.Serial)
            {
                var serial = new SerialStreamTransport(
                    "/dev/daqifi-1315", new SerialTransportOptions { LivenessCheckInterval = TimeSpan.Zero })
                {
                    PortOpener = port =>
                    {
                        port.Disposed += (_, _) => _portDisposed = true;
                        FailIfDue();
                    }
                };
                Transport = serial;
                _hasLetGo = () => _portDisposed;
                return;
            }

            _listener.Start();
            var endPoint = (IPEndPoint)_listener.LocalEndpoint;
            var tcp = new TcpStreamTransport(endPoint.Address, endPoint.Port)
            {
                ConnectTaskFactory = async (client, token) =>
                {
                    FailIfDue();
                    await client.ConnectAsync(endPoint, token);
                }
            };
            Transport = tcp;
            _hasLetGo = () => !tcp.IsDropDetectionArmed;
        }

        public IStreamTransport Transport { get; }

        public int Dials { get; private set; }

        public Action? OnDial { get; init; }

        /// <summary>Whether nothing of the last connection is left behind.</summary>
        public bool HasLetGo => _hasLetGo();

        /// <summary>What a handler subscribed now is told, in order.</summary>
        public List<bool> RecordStatus()
        {
            var seen = new List<bool>();
            Transport.StatusChanged += (_, e) => seen.Add(e.IsConnected);
            return seen;
        }

        public void Dispose()
        {
            Transport.Dispose();
            _listener.Stop();
        }

        private void FailIfDue()
        {
            Dials++;
            OnDial?.Invoke();
            if (Dials <= _failingDials)
            {
                throw new IOException($"dial {Dials} failed");
            }
        }
    }
}
