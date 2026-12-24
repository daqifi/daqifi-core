using System.Net;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;
using Daqifi.Core.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// Issue #1249: the registry used to dispose a device that was between reconnect attempts as soon
/// as any other device was registered, because such a device is not connected.
/// </summary>
/// <remarks>
/// The reconnect backoff runs on a fake clock, so a device that dropped stays in it until the test
/// says otherwise.
/// </remarks>
public class DaqifiDeviceRegistryReconnectTests
{
    private const string Serial = "1001";
    private const string OtherSerial = "2002";

    #region Another device is registered

    [Fact]
    public async Task Register_UnrelatedDevice_LeavesAReconnectingDeviceToComeBack()
    {
        using var registry = new DaqifiDeviceRegistry();
        var removals = RecordRemovals(registry);
        var dropped = new Board("dropped", Serial);
        registry.Register(dropped.Device);
        dropped.DropAndWaitForBackoff();

        var result = registry.Register(new Board("other", OtherSerial).Device);

        Assert.Equal(DeviceRegistrationOutcome.Registered, result.Outcome);
        Assert.Empty(removals);
        Assert.Equal(2, registry.Count);

        await dropped.ReconnectAsync();
        Assert.True(dropped.Device.IsConnected);
        Assert.Same(dropped.Device, registry.Find(DeviceIdentity.Create(Serial))!.Device);
    }

    [Fact]
    public async Task ConnectAsync_UnrelatedDevice_LeavesAReconnectingDeviceAlone()
    {
        var dropped = new Board("dropped", Serial);
        var other = new Board("other", OtherSerial);
        using var registry = RegistryConnectingTo(dropped, other);
        var removals = RecordRemovals(registry);
        await registry.ConnectAsync(Usb("COM3", Serial));
        dropped.DropAndWaitForBackoff();

        var result = await registry.ConnectAsync(Usb("COM4", OtherSerial));

        Assert.Equal(DeviceRegistrationOutcome.Registered, result.Outcome);
        Assert.Empty(removals);
        Assert.True(dropped.Device.IsReconnecting);
    }

    [Fact]
    public async Task Register_FromTheHandlerOfTheDrop_LeavesTheDroppedDeviceToReconnect()
    {
        using var registry = new DaqifiDeviceRegistry();
        var removals = RecordRemovals(registry);
        var dropped = new Board("dropped", Serial);
        registry.Register(dropped.Device);

        // Lost is announced before the reconnect loop is claimed.
        bool? reconnectingAtLost = null;
        dropped.Device.StateChanged += (_, e) =>
        {
            if (e.CurrentState == DeviceState.Lost)
            {
                reconnectingAtLost = dropped.Device.IsReconnecting;
                registry.Register(new Board("other", OtherSerial).Device);
            }
        };

        dropped.DropAndWaitForBackoff();

        Assert.False(reconnectingAtLost);
        Assert.Empty(removals);
        Assert.Equal(2, registry.Count);
        await dropped.ReconnectAsync();
    }

    [Fact]
    public void Register_AfterADropWithReconnectOff_PrunesTheDroppedDevice()
    {
        using var registry = new DaqifiDeviceRegistry();
        var removals = RecordRemovals(registry);
        var dropped = new Board("dropped", Serial);
        dropped.Device.ReconnectOptions = ReconnectOptions.Disabled;
        registry.Register(dropped.Device);
        dropped.Transport.Drop();

        registry.Register(new Board("other", OtherSerial).Device);

        Assert.Same(dropped.Device, Assert.Single(removals).Registration.Device);
    }

    #endregion

    #region The reconnect ends without a session

    [Fact]
    public async Task Register_AfterAReconnectGaveUp_PrunesTheDevice()
    {
        using var registry = new DaqifiDeviceRegistry();
        var removals = RecordRemovals(registry);
        var dropped = new Board("dropped", Serial);
        registry.Register(dropped.Device);
        dropped.DropAndWaitForBackoff();
        await dropped.GiveUpAsync();
        WaitUntil.That(() => !dropped.Device.IsReconnecting, "the reconnect loop never finished");

        registry.Register(new Board("other", OtherSerial).Device);

        var removal = Assert.Single(removals);
        Assert.Same(dropped.Device, removal.Registration.Device);
        Assert.Equal(DeviceRemovalReason.Disconnected, removal.Reason);
        Assert.Equal(1, registry.Count);
    }

    [Fact]
    public async Task Register_FromTheHandlerOfAReconnectThatGaveUp_PrunesTheDevice()
    {
        using var registry = new DaqifiDeviceRegistry();
        var removals = RecordRemovals(registry);
        var dropped = new Board("dropped", Serial);
        registry.Register(dropped.Device);

        // The loop that gave up is still running while it reports that.
        bool? reconnectingAtFailure = null;
        dropped.Device.ReconnectFailed += (_, _) =>
        {
            reconnectingAtFailure = dropped.Device.IsReconnecting;
            registry.Register(new Board("other", OtherSerial).Device);
        };

        dropped.DropAndWaitForBackoff();
        await dropped.GiveUpAsync();

        Assert.True(reconnectingAtFailure);
        Assert.Same(dropped.Device, Assert.Single(removals).Registration.Device);
    }

    [Fact]
    public async Task Register_AfterAReconnectWasCancelled_PrunesTheDevice()
    {
        using var registry = new DaqifiDeviceRegistry();
        var removals = RecordRemovals(registry);
        var dropped = new Board("dropped", Serial);
        registry.Register(dropped.Device);
        dropped.DropAndWaitForBackoff();
        await dropped.CancelAsync();
        Assert.Equal(DeviceState.Lost, dropped.Device.State);

        registry.Register(new Board("other", OtherSerial).Device);

        Assert.Same(dropped.Device, Assert.Single(removals).Registration.Device);
    }

    [Fact]
    public async Task Register_AfterACancelledReconnectAndANewSession_TreatsTheNextDropAsNew()
    {
        using var registry = new DaqifiDeviceRegistry();
        var removals = RecordRemovals(registry);
        var dropped = new Board("dropped", Serial);
        registry.Register(dropped.Device);
        dropped.DropAndWaitForBackoff();
        await dropped.CancelAsync();
        dropped.Device.Connect();

        dropped.Device.StateChanged += (_, e) =>
        {
            if (e.CurrentState == DeviceState.Lost)
            {
                registry.Register(new Board("other", OtherSerial).Device);
            }
        };
        dropped.DropAndWaitForBackoff();

        Assert.Empty(removals);
        Assert.Equal(2, registry.Count);
    }

    #endregion

    #region The reconnecting board is registered again

    [Theory]
    [InlineData("the same board", "COM4", Serial, null)]
    [InlineData("the same port, before the board has identified itself", "COM3", "", null)]
    [InlineData("the same key", "COM4", "", "my-device")]
    public async Task ConnectAsync_InPlaceOfAReconnectingDevice_ReplacesItBeforeConnecting(
        string because, string portName, string discoveredSerial, string? key)
    {
        var dropped = new Board("dropped", Serial);
        var replacement = new Board("replacement", Serial);
        DeviceState? droppedStateAtConnect = null;
        using var registry = new DaqifiDeviceRegistry((_, _, _) =>
        {
            droppedStateAtConnect = dropped.Device.State;
            return Task.FromResult<DaqifiStreamingDevice>(replacement.Device);
        });
        var removals = RecordRemovals(registry);
        registry.DuplicatePolicy = _ => throw new InvalidOperationException("nothing to ask: no live connection");
        registry.Register(dropped.Device, Usb("COM3", Serial), "my-device");
        dropped.DropAndWaitForBackoff();

        var result = await registry.ConnectAsync(Usb(portName, discoveredSerial), key);

        // Closed first, so its reconnect cannot take the port from the new connection.
        Assert.True(droppedStateAtConnect == DeviceState.Disposed, because);
        Assert.Equal(DeviceRegistrationOutcome.Registered, result.Outcome);
        Assert.Same(replacement.Device, Assert.Single(registry.Devices).Device);
        Assert.Equal(DeviceRemovalReason.Disconnected, Assert.Single(removals).Reason);
    }

    [Fact]
    public async Task ConnectAsync_ToTheAddressAReconnectingDeviceUses_ReplacesItOverWifiToo()
    {
        var dropped = new Board("dropped", Serial);
        using var registry = RegistryConnectingTo(dropped, new Board("replacement", Serial));
        await registry.ConnectAsync(Wifi(9760, Serial));
        dropped.DropAndWaitForBackoff();

        await registry.ConnectAsync(Wifi(9760, ""));

        Assert.Equal(DeviceState.Disposed, dropped.Device.State);
        Assert.Equal(1, registry.Count);
    }

    [Fact]
    public void Register_SameBoardAsAReconnectingDevice_ReplacesIt()
    {
        using var registry = new DaqifiDeviceRegistry();
        var dropped = new Board("dropped", Serial);
        var replacement = new Board("replacement", Serial);
        registry.Register(dropped.Device);
        dropped.DropAndWaitForBackoff();

        var result = registry.Register(replacement.Device);

        Assert.Equal(DeviceRegistrationOutcome.Registered, result.Outcome);
        Assert.Same(replacement.Device, Assert.Single(registry.Devices).Device);
        Assert.Equal(DeviceState.Disposed, dropped.Device.State);
    }

    #endregion

    #region The reconnect moves on while the registration is being made

    [Fact]
    public async Task ConnectAsync_ReconnectCompletesWhileConnecting_KeepsTheReconnectedDevice()
    {
        var dropped = new Board("dropped", Serial);
        var second = new Board("second", Serial);
        using var registry = new DaqifiDeviceRegistry(async (_, _, _) =>
        {
            await dropped.ReconnectAsync();
            return second.Device;
        });
        registry.Register(dropped.Device, Usb("COM3", Serial));
        dropped.DropAndWaitForBackoff();

        // Which board this is only becomes known once it is connected.
        var result = await registry.ConnectAsync(Usb("COM4", ""));

        Assert.Equal(DeviceRegistrationOutcome.DuplicateRejected, result.Outcome);
        Assert.Same(dropped.Device, result.Device);
        Assert.True(result.Device!.IsConnected);
        Assert.Equal(DeviceState.Disposed, second.Device.State);
    }

    [Fact]
    public async Task ConnectAsync_ReconnectGivesUpWhileConnecting_PrunesTheDevice()
    {
        var dropped = new Board("dropped", Serial);
        var other = new Board("other", OtherSerial);
        using var registry = new DaqifiDeviceRegistry(async (_, _, _) =>
        {
            await dropped.GiveUpAsync();
            return other.Device;
        });
        registry.Register(dropped.Device, Usb("COM3", Serial));
        dropped.DropAndWaitForBackoff();

        var result = await registry.ConnectAsync(Usb("COM4", OtherSerial));

        Assert.Same(other.Device, result.Device);
        Assert.Same(other.Device, Assert.Single(registry.Devices).Device);
    }

    [Fact]
    public void Register_ExistingDeviceDropsWhileThePolicyDecides_RegistersTheConnectedOne()
    {
        using var registry = new DaqifiDeviceRegistry();
        var existing = new Board("existing", Serial);
        var second = new Board("second", Serial);
        registry.Register(existing.Device);
        registry.DuplicatePolicy = _ =>
        {
            existing.DropAndWaitForBackoff();
            return DuplicateDeviceAction.KeepExisting;
        };

        var result = registry.Register(second.Device);

        Assert.Equal(DeviceRegistrationOutcome.Registered, result.Outcome);
        Assert.Same(second.Device, result.Device);
        Assert.True(second.Device.IsConnected);
        Assert.Equal(1, registry.Count);
    }

    [Fact]
    public async Task ConnectAsync_ExistingDeviceDropsWhileThePolicyDecides_ConnectsTheNewOne()
    {
        var existing = new Board("existing", Serial);
        var second = new Board("second", Serial);
        using var registry = RegistryConnectingTo(existing, second);
        await registry.ConnectAsync(Usb("COM3", Serial));
        registry.DuplicatePolicy = _ =>
        {
            existing.DropAndWaitForBackoff();
            return DuplicateDeviceAction.KeepExisting;
        };

        var result = await registry.ConnectAsync(Wifi(9760, Serial));

        Assert.Equal(DeviceRegistrationOutcome.Registered, result.Outcome);
        Assert.Same(second.Device, result.Device);
        Assert.True(result.Device!.IsConnected);
    }

    [Fact]
    public void Register_RegisteredDeviceDropsWhileBeingRegisteredAgain_IsNotDisposed()
    {
        using var registry = new DaqifiDeviceRegistry();
        var device = new Board("device", Serial);
        registry.Register(device.Device, key: "mine");
        registry.Register(new Board("other", OtherSerial).Device, key: "taken");

        // The registry reads the location while it registers the device, which is when it drops.
        var result = registry.Register(
            device.Device, new InfoThatRunsWhenRead(device.DropAndWaitForBackoff), key: "taken");

        Assert.Equal("mine", result.Key);
        Assert.True(device.Device.IsReconnecting);
    }

    #endregion

    #region Explicit requests and lookups

    [Fact]
    public void PruneDisconnected_RemovesAReconnectingDevice()
    {
        using var registry = new DaqifiDeviceRegistry();
        var dropped = new Board("dropped", Serial);
        registry.Register(dropped.Device);
        dropped.DropAndWaitForBackoff();

        Assert.Equal(1, registry.PruneDisconnected());

        Assert.Equal(0, registry.Count);
        Assert.Equal(DeviceState.Disposed, dropped.Device.State);
    }

    [Fact]
    public void Lookups_ReturnAReconnectingDevice()
    {
        using var registry = new DaqifiDeviceRegistry();
        var dropped = new Board("dropped", Serial);
        registry.Register(dropped.Device, key: "mine");
        dropped.DropAndWaitForBackoff();

        Assert.True(registry.TryGetDevice("mine", out var found));
        Assert.Same(dropped.Device, found);
        Assert.False(found!.IsConnected);
    }

    #endregion

    #region Helpers

    private static List<DeviceRemovedEventArgs> RecordRemovals(DaqifiDeviceRegistry registry)
    {
        var removals = new List<DeviceRemovedEventArgs>();
        registry.DeviceRemoved += (_, e) => removals.Add(e);
        return removals;
    }

    private static DaqifiDeviceRegistry RegistryConnectingTo(params Board[] boards)
    {
        var next = 0;
        return new DaqifiDeviceRegistry(
            (_, _, _) => Task.FromResult<DaqifiStreamingDevice>(boards[next++].Device));
    }

    private static DeviceInfo Usb(string portName, string serialNumber) => new()
    {
        Name = "usb",
        ConnectionType = ConnectionType.Serial,
        SerialNumber = serialNumber,
        PortName = portName
    };

    private static DeviceInfo Wifi(int port, string serialNumber) => new()
    {
        Name = "wifi",
        ConnectionType = ConnectionType.Wifi,
        SerialNumber = serialNumber,
        IpAddress = IPAddress.Parse("192.168.1.50"),
        Port = port
    };

    /// <summary>A discovery result that runs an action the first time its location is read.</summary>
    private sealed class InfoThatRunsWhenRead(Action action) : IDeviceInfo
    {
        private Action? _action = action;

        public string? LocationKey
        {
            get
            {
                Interlocked.Exchange(ref _action, null)?.Invoke();
                return null;
            }
        }

        public string Name => "info";
        public string SerialNumber => string.Empty;
        public string FirmwareVersion => string.Empty;
        public IPAddress? IpAddress => null;
        public string? MacAddress => null;
        public int? Port => null;
        public IPAddress? LocalInterfaceAddress => null;
        public DeviceType Type => DeviceType.Unknown;
        public bool IsPowerOn => true;
        public ConnectionType ConnectionType => ConnectionType.Unknown;
        public string? PortName => null;
        public string? DevicePath => null;
    }

    /// <summary>A connected device that reconnects once, after a backoff on its own fake clock.</summary>
    private sealed class Board
    {
        private readonly FakeTimeProvider _clock = new();

        public Board(string name, string serialNumber)
        {
            Device = new ReconnectingDevice(name, Transport)
            {
                ReconnectOptions = new ReconnectOptions { Enabled = true, MaximumAttempts = 1 }
            };
            Device.SetTimeProviderForTesting(_clock);
            Device.UpdateMetadata(metadata => metadata with { SerialNumber = serialNumber });
            Device.Connect();
        }

        public DroppableTransport Transport { get; } = new();

        public DaqifiStreamingDevice Device { get; }

        public void DropAndWaitForBackoff()
        {
            Transport.Drop();
            WaitUntil.That(
                () => Device.State == DeviceState.Retrying, "the reconnect loop never reached its backoff");
        }

        public async Task ReconnectAsync()
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Device.Reconnected += (_, _) => done.TrySetResult();
            await FakeClockPump.UntilAsync(_clock, done.Task, TimeSpan.FromSeconds(1), "never reconnected");
        }

        public async Task GiveUpAsync()
        {
            Transport.RefuseConnects = true;
            var done = ReconnectFailed();
            await FakeClockPump.UntilAsync(_clock, done, TimeSpan.FromSeconds(1), "never gave up");
        }

        public async Task CancelAsync()
        {
            var done = ReconnectFailed();
            Device.CancelReconnect();
            await done.WaitAsync(WaitUntil.DefaultTimeout);
            WaitUntil.That(() => !Device.IsReconnecting, "the cancelled reconnect loop never finished");
        }

        private Task ReconnectFailed()
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Device.ReconnectFailed += (_, _) => done.TrySetResult();
            return done.Task;
        }
    }

    /// <summary>A device whose initialization needs no board to answer.</summary>
    private sealed class ReconnectingDevice(string name, IStreamTransport transport)
        : DaqifiStreamingDevice(name, transport)
    {
        public override Task InitializeAsync(
            TimeSpan? channelPopulationTimeout = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class DroppableTransport : IStreamTransport
    {
        private volatile bool _isConnected;

        public volatile bool RefuseConnects;

        public Stream Stream { get; private set; } = new SilentStream();

        public bool IsConnected => _isConnected;

        public string ConnectionInfo => "Droppable";

        public bool IsUsbConnection => false;

        public event EventHandler<TransportStatusEventArgs>? StatusChanged;

        public void Drop()
        {
            _isConnected = false;
            StatusChanged?.Invoke(
                this, new TransportStatusEventArgs(false, ConnectionInfo, new IOException("the device went away")));
        }

        public Task ConnectAsync(
            ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default)
        {
            if (RefuseConnects)
            {
                throw new IOException("the device is not back");
            }

            Stream = new SilentStream();
            _isConnected = true;
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            _isConnected = false;
            return Task.CompletedTask;
        }

        public void Dispose() => _isConnected = false;
    }

    /// <summary>Accepts every write and never has anything to read.</summary>
    private sealed class SilentStream : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            // Paces the device's reader thread, which reads again at once after an empty read.
            Thread.Sleep(20);
            return 0;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
        }
    }

    #endregion
}
