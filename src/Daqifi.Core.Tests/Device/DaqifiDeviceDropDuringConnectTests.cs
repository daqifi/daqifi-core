using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Tests.TestSupport;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Xunit;
using LiveStream = Daqifi.Core.Tests.Device.DaqifiDeviceLifecycleStateTests.LiveStream;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// Issue #1248: a link that drops while a connect is still being completed must not leave a device
/// that reads Connected over a dead writer or a closed transport.
/// </summary>
public class DaqifiDeviceDropDuringConnectTests
{
    #region A drop that lands before the device reads Connected

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADropWhileThePumpsAreBuilt_TheNextConnectWorks(bool useAsync)
    {
        using var transport = new DroppingTransport();
        using var device = new DaqifiDevice("Device", transport);
        transport.OnStreamRead = transport.Drop;

        // Whether this connect throws or ends on Lost is not the point here. The next one is.
        await Record.ExceptionAsync(() => ConnectAsync(device, useAsync));
        Assert.False(device.IsConnected);

        await ConnectAsync(device, useAsync);

        Assert.Equal(DeviceState.Connected, device.State);
        AssertCommandsReach(device, transport.CurrentStream);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADropJustBeforeConnected_IsReportedAsLostOnce(bool useAsync)
    {
        using var transport = new DroppingTransport();
        using var device = new DaqifiDevice("Device", transport);
        var states = RecordStates(device);
        DropAsThePumpsStart(device, transport.Drop);

        await ConnectAsync(device, useAsync);

        Assert.Equal(DeviceState.Lost, device.State);
        Assert.Equal(new[] { DeviceState.Connecting, DeviceState.Connected, DeviceState.Lost }, states);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADropJustBeforeConnected_StartsTheAutomaticReconnect(bool useAsync)
    {
        using var transport = new DroppingTransport();
        using var device = new DaqifiDevice("Device", transport) { ReconnectOptions = NeverReachesItsFirstAttempt };
        DropAsThePumpsStart(device, transport.Drop);
        bool? wasReconnectingAtLost = null;
        device.StateChanged += (_, e) =>
        {
            if (e.CurrentState == DeviceState.Lost)
            {
                wasReconnectingAtLost = device.IsReconnecting;
            }
        };

        await ConnectAsync(device, useAsync);

        Assert.True(device.IsReconnecting);

        // Reported before anything is done about it, as for any other drop.
        Assert.False(wasReconnectingAtLost);
    }

    [Fact]
    public void ADropTheTransportReportsDuringTheCheck_IsHandledOnce()
    {
        using var transport = new DroppingTransport();
        using var device = new DaqifiDevice("Device", transport) { ReconnectOptions = NeverReachesItsFirstAttempt };
        var states = RecordStates(device);
        var attempts = 0;
        device.ReconnectAttempt += (_, _) => Interlocked.Increment(ref attempts);

        // The transport reads closed, and its own event arrives in the middle of the connect's look
        // at it: the event finds the device Connected and handles the drop first.
        DropAsThePumpsStart(device, () =>
        {
            transport.Close();
            transport.OnIsConnectedRead = transport.RaiseDropped;
        });

        device.Connect();
        transport.RaiseDropped();

        Assert.Equal(DeviceState.Lost, device.State);
        WaitUntil.That(() => Volatile.Read(ref attempts) == 1, "the reconnect never started");
        Assert.Single(states, DeviceState.Lost);

        // A drop handled twice leaves a second one recorded for the loop to replay when it ends.
        Assert.Null(TurnedAwayDrop(device));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADropFoundWhileACallerWaitsToDisconnect_DoesNotReconnect(bool useAsync)
    {
        using var transport = new DroppingTransport();
        using var device = new DaqifiDevice("Device", transport) { ReconnectOptions = NeverReachesItsFirstAttempt };
        using var connectIsInFlight = new ManualResetEventSlim();

        // Started before the connect, so it is not part of the connect's own flow.
        var disconnecting = new Thread(() =>
        {
            connectIsInFlight.Wait();
            device.Disconnect();
        });
        disconnecting.Start();

        DropAsThePumpsStart(device, () =>
        {
            var epoch = SessionEpoch(device);
            connectIsInFlight.Set();
            WaitUntil.That(() => SessionEpoch(device) != epoch, "the disconnect never superseded the connect");
            transport.Drop();
        });

        await ConnectAsync(device, useAsync);
        Assert.True(disconnecting.Join(WaitUntil.DefaultTimeout));

        Assert.Equal(DeviceState.Disconnected, device.State);
        Assert.False(device.IsReconnecting);
        Assert.Equal(1, transport.OpenCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHandlerThatReconnectsOnConnected_KeepsTheSessionItBuilt(bool useAsync)
    {
        using var transport = new DroppingTransport();
        using var device = new DaqifiDevice("Device", transport) { ReconnectOptions = NeverReachesItsFirstAttempt };
        var handled = false;
        device.StateChanged += (_, e) =>
        {
            if (e.CurrentState == DeviceState.Connected && !handled)
            {
                handled = true;
                device.Disconnect();
                device.Connect();
            }
        };
        DropAsThePumpsStart(device, transport.Drop);

        await ConnectAsync(device, useAsync);

        Assert.Equal(DeviceState.Connected, device.State);
        AssertCommandsReach(device, transport.CurrentStream);
        await WaitUntil.ThatAsync(() => !device.IsReconnecting, "the superseded reconnect never stopped");
        Assert.Equal(DeviceState.Connected, device.State);
        Assert.Equal(2, transport.OpenCount);
    }

    #endregion

    #region A drop reported late, after the transport has connected again

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public async Task ALossReportedAfterReconnecting_LeavesTheNewSessionAlone(bool useAsync, int reconnects)
    {
        using var transport = new DroppingTransport();
        using var device = new DaqifiDevice("Device", transport);
        var states = RecordStates(device);
        DropAsThePumpsStart(device, transport.Close);
        await ConnectAsync(device, useAsync);
        Assert.Equal(DeviceState.Lost, device.State);

        for (var i = 0; i < reconnects; i++)
        {
            await ConnectAsync(device, useAsync);
            if (i < reconnects - 1)
            {
                device.Disconnect();
            }
        }

        transport.RaiseDropped();

        Assert.Equal(DeviceState.Connected, device.State);
        Assert.Single(states, DeviceState.Lost);
        AssertCommandsReach(device, transport.CurrentStream);

        // The new session's own drop still counts.
        transport.Drop();
        Assert.Equal(DeviceState.Lost, device.State);
        Assert.Equal(2, states.Count(state => state == DeviceState.Lost));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALossReportedAfterTheNewLinkDroppedToo_IsNotReportedTwice(bool useAsync)
    {
        using var transport = new DroppingTransport();
        using var device = new DaqifiDevice("Device", transport);
        var states = RecordStates(device);
        DropAsThePumpsStart(device, transport.Close);
        await ConnectAsync(device, useAsync);
        await ConnectAsync(device, useAsync);

        transport.Close();
        transport.RaiseDropped();
        transport.RaiseDropped();

        Assert.Equal(DeviceState.Lost, device.State);
        Assert.Equal(2, states.Count(state => state == DeviceState.Lost));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALossReportedWhileTheNextConnectCompletes_LeavesItAlone(bool useAsync)
    {
        using var transport = new DroppingTransport();
        using var device = new DaqifiDevice("Device", transport);
        var states = RecordStates(device);
        DropAsThePumpsStart(device, transport.Close);
        await ConnectAsync(device, useAsync);

        // Between the redial and the new session's Connected.
        transport.OnStreamRead = transport.RaiseDropped;
        await ConnectAsync(device, useAsync);

        Assert.Equal(DeviceState.Connected, device.State);
        Assert.Single(states, DeviceState.Lost);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ATcpLossHeldUpPastAReconnect_IsNotTakenForTheNewConnections(bool useAsync, bool newLinkDropsFirst)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var transport = new TcpStreamTransport(
                IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            using var held = new ManualResetEventSlim();
            using var isHeld = new ManualResetEventSlim();
            var holdNext = true;

            // Subscribed before the device, so the device hears of the first loss only once released.
            transport.StatusChanged += (_, e) =>
            {
                if (!e.IsConnected && holdNext)
                {
                    holdNext = false;
                    isHeld.Set();
                    held.Wait(WaitUntil.DefaultTimeout);
                }
            };

            using var device = new DaqifiDevice("Device", transport);
            var states = RecordStates(device);
            await ConnectAsync(device, useAsync);
            var firstStream = transport.Stream;
            var losing = new Thread(() => transport.HandleConnectionLost(new IOException("reset"), firstStream));
            losing.Start();
            Assert.True(isHeld.Wait(WaitUntil.DefaultTimeout));

            device.Disconnect();
            await ConnectAsync(device, useAsync);
            if (newLinkDropsFirst)
            {
                transport.HandleConnectionLost(new IOException("reset"), transport.Stream);
                Assert.Single(states, DeviceState.Lost);
            }

            held.Set();
            Assert.True(losing.Join(WaitUntil.DefaultTimeout));

            Assert.Equal(newLinkDropsFirst ? DeviceState.Lost : DeviceState.Connected, device.State);
            if (!newLinkDropsFirst)
            {
                Assert.DoesNotContain(DeviceState.Lost, states);
                transport.HandleConnectionLost(new IOException("reset"), transport.Stream);
            }

            Assert.Equal(DeviceState.Lost, device.State);
            Assert.Single(states, DeviceState.Lost);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public void ALossReportedByATransportThatStillReadsConnected_IsBelieved()
    {
        using var transport = new DroppingTransport();
        using var device = new DaqifiDevice("Device", transport);
        device.Connect();

        transport.RaiseDropped();

        Assert.Equal(DeviceState.Lost, device.State);
    }

    #endregion

    #region Whose session a drop belongs to

    [Fact]
    public void ADropReportedWhileACallerWaitsToDisconnect_DoesNotReconnect()
    {
        using var transport = new DroppingTransport();
        using var device = new HookedDevice(transport) { ReconnectOptions = NeverReachesItsFirstAttempt };
        using var connectIsInFlight = new ManualResetEventSlim();
        var disconnecting = new Thread(() =>
        {
            connectIsInFlight.Wait();
            device.Disconnect();
        });
        disconnecting.Start();

        // The session is live and the connect has not let go yet, so the disconnect has to wait.
        device.OnConnected = () =>
        {
            var epoch = SessionEpoch(device);
            connectIsInFlight.Set();
            WaitUntil.That(() => SessionEpoch(device) != epoch, "the disconnect never superseded the connect");
            transport.Drop();
            Assert.Equal(DeviceState.Lost, device.State);
        };

        device.Connect();
        Assert.True(disconnecting.Join(WaitUntil.DefaultTimeout));

        Assert.Null(device.HookFailure);
        Assert.Equal(DeviceState.Disconnected, device.State);
        Assert.False(device.IsReconnecting);
        Assert.Equal(1, transport.OpenCount);
    }

    [Fact]
    public async Task ADropAfterAConnectThatNeverHadItsTurn_StillReconnects()
    {
        using var transport = new DroppingTransport();
        using var device = new DaqifiDevice("Device", transport) { ReconnectOptions = NeverReachesItsFirstAttempt };
        device.Connect();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => device.ConnectAsync(new CancellationToken(canceled: true)));
        Assert.Equal(DeviceState.Connected, device.State);

        transport.Drop();

        Assert.Equal(DeviceState.Lost, device.State);
        Assert.True(device.IsReconnecting);
    }

    #endregion

    #region A connect on a device that is already connected

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADropDuringAConnectOnALiveDevice_GetsPumpsForTheNewStream(bool useAsync)
    {
        using var transport = new DroppingTransport();
        using var device = new DaqifiDevice("Device", transport);
        device.Connect();

        // Ignored by the device, which is already Connecting. The transport then dials again.
        device.StateChanged += (_, e) =>
        {
            if (e.CurrentState == DeviceState.Connecting)
            {
                transport.Drop();
            }
        };

        await ConnectAsync(device, useAsync);

        Assert.Equal(2, transport.OpenCount);
        Assert.Equal(DeviceState.Connected, device.State);
        AssertCommandsReach(device, transport.CurrentStream);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARepeatedConnectOnALiveDevice_KeepsItsPumps(bool useAsync)
    {
        using var transport = new DroppingTransport();
        using var device = new DaqifiDevice("Device", transport);
        device.Connect();
        var producer = Field(device, "_messageProducer");
        var consumer = Field(device, "_messageConsumer");

        await ConnectAsync(device, useAsync);

        Assert.Same(producer, Field(device, "_messageProducer"));
        Assert.Same(consumer, Field(device, "_messageConsumer"));
    }

    #endregion

    #region A connect that fails after the transport opened

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailureAfterTheTransportOpened_ClosesEverythingAndKeepsTheOriginalException(bool useAsync)
    {
        using var transport = new DroppingTransport();
        using var device = new DaqifiDevice("Device", transport);
        device.Connect();
        var failure = new InvalidOperationException("the stream could not be taken");
        transport.OnStreamRead = () => throw failure;
        transport.CloseFailure = new IOException("the port went away");

        var thrown = await Record.ExceptionAsync(() => ConnectAsync(device, useAsync));

        Assert.Same(failure, thrown);
        Assert.Equal(DeviceState.Disconnected, device.State);
        Assert.False(transport.IsConnected);
        Assert.Null(Field(device, "_messageProducer"));
        Assert.Null(Field(device, "_messageConsumer"));

        await ConnectAsync(device, useAsync);

        Assert.Equal(DeviceState.Connected, device.State);
        AssertCommandsReach(device, transport.CurrentStream);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeviceOverACallersStream_KeepsItsWriterWhenTheStartFails(bool useAsync)
    {
        // Nothing can build that writer again: there is no transport to take a stream from.
        using var stream = new LiveStream();
        using var device = new StreamOnlyDevice(stream);
        var writer = Field(device, "_messageProducer");
        var failing = new ScriptedProducer(() => throw new IOException("the writer could not start"));
        SetField(device, "_messageProducer", failing);

        await Assert.ThrowsAsync<IOException>(() => ConnectAsync(device, useAsync));
        await ConnectAsync(device, useAsync);

        Assert.Same(failing, Field(device, "_messageProducer"));
        Assert.True(failing.IsRunning);
        Assert.Equal(DeviceState.Connected, device.State);
        ((IDisposable)writer!).Dispose();
    }

    #endregion

    /// <summary>The loop starts, and then waits out a backoff no test waits for.</summary>
    private static ReconnectOptions NeverReachesItsFirstAttempt => new()
    {
        Enabled = true,
        InitialDelay = TimeSpan.FromHours(1),
        MaximumDelay = TimeSpan.FromHours(1)
    };

    private static Task ConnectAsync(DaqifiDevice device, bool useAsync)
    {
        if (useAsync)
        {
            return device.ConnectAsync();
        }

        device.Connect();
        return Task.CompletedTask;
    }

    /// <summary>
    /// The states the device reports. A queue that can be read while it grows, because a reconnect
    /// in the background goes on reporting states while the test looks at them.
    /// </summary>
    private static ConcurrentQueue<DeviceState> RecordStates(DaqifiDevice device)
    {
        var states = new ConcurrentQueue<DeviceState>();
        device.StateChanged += (_, e) => states.Enqueue(e.CurrentState);
        return states;
    }

    private static void AssertCommandsReach(DaqifiDevice device, LiveStream stream)
    {
        device.Send(ScpiMessageProducer.GetDeviceInfo);
        WaitUntil.That(
            () => stream.WrittenByteCount > 0,
            "the command never reached the stream the transport is connected on");
    }

    /// <summary>
    /// Runs <paramref name="drop"/> after the connect has taken the transport's stream and before it
    /// makes the device Connected.
    /// </summary>
    private static void DropAsThePumpsStart(DaqifiDevice device, Action drop) =>
        SetField(device, "_messageProducer", new ScriptedProducer(drop));

    private static object? Field(DaqifiDevice device, string name) => FieldInfo(name).GetValue(device);

    private static void SetField(DaqifiDevice device, string name, object? value) =>
        FieldInfo(name).SetValue(device, value);

    private static FieldInfo FieldInfo(string name) =>
        typeof(DaqifiDevice).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static int SessionEpoch(DaqifiDevice device) => (int)SupervisorField(device, "_sessionEpoch")!;

    private static object? TurnedAwayDrop(DaqifiDevice device) => SupervisorField(device, "_turnedAwayDropEpoch");

    private static object? SupervisorField(DaqifiDevice device, string name)
    {
        var supervisor = Field(device, "_reconnect")!;
        return supervisor.GetType()
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(supervisor);
    }

    private sealed class StreamOnlyDevice(Stream stream) : DaqifiDevice("Device", stream, null);

    /// <summary>Runs something once it is Connected and still inside the connect.</summary>
    private sealed class HookedDevice(IStreamTransport transport) : DaqifiDevice("Device", transport)
    {
        public Action? OnConnected { get; set; }

        public Exception? HookFailure { get; private set; }

        internal override void OnStateChanged(DeviceState previous, DeviceState current)
        {
            base.OnStateChanged(previous, current);
            if (current == DeviceState.Connected)
            {
                HookFailure = Record.Exception(() => OnConnected?.Invoke());
            }
        }
    }

    /// <summary>
    /// A transport that behaves as the serial and TCP ones do across a drop: closed before it says
    /// so, saying so once, and handing out a new stream on the next connect. The hooks run once, on
    /// the thread doing the reading, which is what places a drop inside a connect.
    /// </summary>
    private sealed class DroppingTransport : IStreamTransport
    {
        private volatile LiveStream? _stream;
        private int _openCount;

        /// <summary>Runs after the next connect-side read of <see cref="Stream"/> took its value.</summary>
        public Action? OnStreamRead { get; set; }

        /// <summary>Runs inside the next read of <see cref="IsConnected"/>.</summary>
        public Action? OnIsConnectedRead { get; set; }

        /// <summary>Thrown by the next close, which still closes.</summary>
        public Exception? CloseFailure { get; set; }

        public LiveStream CurrentStream { get; private set; } = new();

        public int OpenCount => Volatile.Read(ref _openCount);

        public bool IsUsbConnection => false;

        public string ConnectionInfo => "Dropping";

        public event EventHandler<TransportStatusEventArgs>? StatusChanged;

        public Stream Stream
        {
            get
            {
                var stream = _stream ?? throw new TransportNotConnectedException("Not connected.");
                var hook = OnStreamRead;
                OnStreamRead = null;
                hook?.Invoke();
                return stream;
            }
        }

        public bool IsConnected
        {
            get
            {
                var hook = OnIsConnectedRead;
                OnIsConnectedRead = null;
                hook?.Invoke();
                return _stream != null;
            }
        }

        public void Close() => _stream = null;

        public void RaiseDropped() => StatusChanged?.Invoke(
            this,
            new TransportStatusEventArgs(false, ConnectionInfo, new IOException("the device went away")));

        public void Drop()
        {
            Close();
            RaiseDropped();
        }

        public Task ConnectAsync(ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default)
        {
            if (_stream == null)
            {
                _stream = CurrentStream = new LiveStream();
                Interlocked.Increment(ref _openCount);
                StatusChanged?.Invoke(this, new TransportStatusEventArgs(true, ConnectionInfo));
            }

            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            if (_stream != null)
            {
                Close();
                StatusChanged?.Invoke(this, new TransportStatusEventArgs(false, ConnectionInfo));
            }

            var failure = CloseFailure;
            CloseFailure = null;
            return failure == null ? Task.CompletedTask : Task.FromException(failure);
        }

        public void Dispose() => _stream = null;
    }

    /// <summary>A writer that runs something, once, as it is started.</summary>
    private sealed class ScriptedProducer(Action onFirstStart) : IMessageProducer<string>
    {
        private Action? _onFirstStart = onFirstStart;

        public bool IsRunning { get; private set; }

        public int QueuedMessageCount => 0;

        public event EventHandler<MessageSendFailedEventArgs<string>>? SendFailed
        {
            add { }
            remove { }
        }

        public void Start()
        {
            var hook = _onFirstStart;
            _onFirstStart = null;
            hook?.Invoke();
            IsRunning = true;
        }

        public void Stop() => IsRunning = false;

        public bool StopSafely(int timeoutMs = 1000)
        {
            IsRunning = false;
            return true;
        }

        public void Send(IOutboundMessage<string> message)
        {
        }

        public void Dispose() => IsRunning = false;
    }
}
