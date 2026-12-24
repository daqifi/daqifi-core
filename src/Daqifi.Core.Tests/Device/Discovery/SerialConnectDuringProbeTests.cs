using System;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device.Discovery;
using Daqifi.Core.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;

namespace Daqifi.Core.Tests.Device.Discovery;

/// <summary>
/// Issue #1219: a scan that ends gives up on its serial probe instead of waiting for it, so the
/// probe can still have the port open. A connect right after it failed with "in use" on a port that
/// only the scan of the same program held. The connect now waits for the probe, with a limit.
/// </summary>
[Collection("SerialDeviceFinder static port-claim state")]
public class SerialConnectDuringProbeTests
{
    private const string PortName = "COM_1219";

    /// <summary>Real time after which a test that hangs fails. No passing test comes near it.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    public SerialConnectDuringProbeTests() => SerialDeviceFinder.ResetPortQuarantineForTests();

    [Theory]
    [InlineData("ContinuousDeviceFinder.StopAsync")]
    [InlineData("ContinuousDeviceFinder.Dispose")]
    [InlineData("ContinuousDeviceFinder.DisposeAsync")]
    [InlineData("ContinuousDeviceFinder.StopAsync over AllTransportsDeviceFinder")]
    [InlineData("DiscoverAsync cancelled")]
    [InlineData("DiscoverAsync timed out")]
    public async Task ConnectAsync_AfterAScanEnded_OpensThePortOnlyOnceTheProbeHasEnded(string how)
    {
        var probe = new HeldProbe();
        await EndAScanAsync(how, probe);
        Assert.False(probe.HasEnded, "The scan is expected to give up on the probe, not to wait for it.");
        using var connect = new ConnectRig(probe);

        var connecting = connect.StartAsync();
        await connect.WaitsForTheProbeAsync();
        probe.End();
        await connecting.WaitAsync(Budget);

        Assert.True(connect.ProbeHadEndedAtOpen);
        Assert.Equal(1, connect.Opens);
    }

    [Fact]
    public async Task ConnectAsync_WhileALiveScanProbesThePort_WaitsForThatProbe()
    {
        var probe = new HeldProbe();
        using var finder = NewFinder(probe);
        var pass = finder.DiscoverAsync();
        await probe.Started.WaitAsync(Budget);
        using var connect = new ConnectRig(probe);

        var connecting = connect.StartAsync();
        await connect.WaitsForTheProbeAsync();
        probe.End();
        await connecting.WaitAsync(Budget);

        Assert.True(connect.ProbeHadEndedAtOpen);
        await pass.WaitAsync(Budget);
    }

    [Fact]
    public async Task ConnectAsync_WhenTheProbeNeverEnds_OpensThePortAfterTheLimit()
    {
        var probe = new HeldProbe();
        await EndAScanAsync("DiscoverAsync cancelled", probe);
        using var connect = new ConnectRig(probe);

        var connecting = connect.StartAsync();
        await connect.WaitsForTheProbeAsync();
        Assert.Equal(0, connect.Opens);

        // The platform decides from here: it refuses the open if the probe does still hold the port.
        connect.Clock.Advance(connect.Transport.ProbeWaitLimit);
        await connecting.WaitAsync(Budget);

        Assert.Equal(1, connect.Opens);
        Assert.False(connect.ProbeHadEndedAtOpen);
        probe.End();
    }

    [Fact]
    public async Task ConnectAsync_WhenTheProbeNeverEnds_WaitsNoLongerThanTheConnectionTimeout()
    {
        var probe = new HeldProbe();
        await EndAScanAsync("DiscoverAsync cancelled", probe);
        using var connect = new ConnectRig(probe);
        var timeout = connect.Transport.ProbeWaitLimit / 2;

        var connecting = connect.StartAsync(timeout);
        await connect.WaitsForTheProbeAsync();
        connect.Clock.Advance(timeout);
        await connecting.WaitAsync(Budget);

        Assert.Equal(1, connect.Opens);
        probe.End();
    }

    [Fact]
    public async Task WaitForProbeToEndAsync_ForAPortThatWasGivenUpLongAgo_DoesNotWait()
    {
        // A wedged port. The first connects after the scan wait for it, the later ones must not.
        var probe = new HeldProbe();
        await EndAScanAsync("DiscoverAsync cancelled", probe);
        var givenUpBy = Environment.TickCount64;
        var limit = TimeSpan.FromMilliseconds(20);
        WaitUntil.That(
            () => Environment.TickCount64 - givenUpBy > limit.TotalMilliseconds, "the clock to pass the limit");

        var wait = SerialPortProbeClaims.WaitForProbeToEndAsync(
            PortName, limit, new FakeTimeProvider(), CancellationToken.None);

        Assert.True(wait.IsCompletedSuccessfully);
        probe.End();
    }

    [Fact]
    public async Task ConnectAsync_CancelledWhileItWaitsForTheProbe_ThrowsWithoutOpeningThePort()
    {
        var probe = new HeldProbe();
        await EndAScanAsync("DiscoverAsync cancelled", probe);
        using var connect = new ConnectRig(probe);
        using var cts = new CancellationTokenSource();

        var connecting = connect.StartAsync(cancellationToken: cts.Token);
        await connect.WaitsForTheProbeAsync();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting.WaitAsync(Budget));
        Assert.Equal(0, connect.Opens);
        probe.End();
    }

    [Fact]
    public async Task ConnectAsync_DisconnectedWhileItWaitsForTheProbe_ThrowsWithoutOpeningThePort()
    {
        var probe = new HeldProbe();
        await EndAScanAsync("DiscoverAsync cancelled", probe);
        using var connect = new ConnectRig(probe);

        var connecting = connect.StartAsync();
        await connect.WaitsForTheProbeAsync();
        await connect.Transport.DisconnectAsync();

        await Assert.ThrowsAsync<TransportNotConnectedException>(() => connecting.WaitAsync(Budget));
        Assert.Equal(0, connect.Opens);
        probe.End();
    }

    [Fact]
    public async Task ConnectAsync_ToAnotherPort_DoesNotWait()
    {
        var probe = new HeldProbe();
        await EndAScanAsync("DiscoverAsync cancelled", probe);
        using var connect = new ConnectRig(probe, "COM_1219_OTHER");

        await connect.StartAsync().WaitAsync(Budget);

        Assert.False(connect.Clock.TimerCreated.IsCompleted);
        Assert.Equal(1, connect.Opens);
        probe.End();
    }

    [Theory]
    [InlineData("COM1219", "com1219")]
    [InlineData("/dev/cu.usbmodem1219", "/dev/tty.usbmodem1219")]
    [InlineData("/dev/tty.usbmodem1219", "/dev/cu.usbmodem1219")]
    public async Task ConnectAsync_ToTheProbedPortUnderItsOtherName_WaitsForTheProbe(string probed, string connected)
    {
        var probe = new HeldProbe();
        await EndAScanAsync("DiscoverAsync cancelled", probe, probed);
        using var connect = new ConnectRig(probe, connected);

        var connecting = connect.StartAsync();
        await connect.WaitsForTheProbeAsync();
        probe.End();
        await connecting.WaitAsync(Budget);

        Assert.True(connect.ProbeHadEndedAtOpen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectAsync_BlockingInsideTheDiscoveredHandler_DoesNotWaitForItsOwnProbe(bool continuous)
    {
        var probe = new HeldProbe();
        probe.End();
        using var connect = new ConnectRig(probe);
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void ConnectInHandler(object? sender, DeviceDiscoveredEventArgs e)
        {
            // The probe of this port must be over before its device is announced. A wait for it here
            // would hold up the scan until the limit, which this clock never reaches.
            connect.StartAsync().GetAwaiter().GetResult();
            connected.TrySetResult();
        }

        var finder = NewFinder(probe);
        if (continuous)
        {
            await using var scan = new ContinuousDeviceFinder(finder, OnePass);
            scan.DeviceDiscovered += ConnectInHandler;
            scan.Start();
            await connected.Task.WaitAsync(Budget);
        }
        else
        {
            using (finder)
            {
                finder.DeviceDiscovered += ConnectInHandler;
                await finder.DiscoverAsync().WaitAsync(Budget);
            }
        }

        Assert.True(connected.Task.IsCompletedSuccessfully);
        Assert.False(connect.Clock.TimerCreated.IsCompleted);
        Assert.Equal(1, connect.Opens);
    }

    /// <summary>Runs a scan until its probe has the port open, and ends the scan in the given way.</summary>
    private static async Task EndAScanAsync(string how, HeldProbe probe, string portName = PortName)
    {
        var finder = NewFinder(probe, portName);
        switch (how)
        {
            case "DiscoverAsync cancelled":
                using (finder)
                using (var cts = new CancellationTokenSource())
                {
                    var pass = finder.DiscoverAsync(cancellationToken: cts.Token);
                    await probe.Started.WaitAsync(Budget);
                    await cts.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pass.WaitAsync(Budget));
                }

                return;

            case "DiscoverAsync timed out":
                using (finder)
                {
                    // A pass that timed out before the pool had started its probe left nothing behind.
                    while (!probe.Started.IsCompleted)
                    {
                        await finder.DiscoverAsync(TimeSpan.FromMilliseconds(50)).WaitAsync(Budget);
                    }
                }

                return;
        }

        IDeviceFinder scanned = how.EndsWith("AllTransportsDeviceFinder", StringComparison.Ordinal)
            ? new AllTransportsDeviceFinder([finder])
            : finder;
        var scan = new ContinuousDeviceFinder(scanned, OnePass);
        scan.Start();
        await probe.Started.WaitAsync(Budget);
        if (how.StartsWith("ContinuousDeviceFinder.StopAsync", StringComparison.Ordinal))
        {
            await scan.StopAsync().WaitAsync(Budget);
        }
        else if (how == "ContinuousDeviceFinder.Dispose")
        {
            scan.Dispose();
        }

        await scan.DisposeAsync().AsTask().WaitAsync(Budget);
    }

    /// <summary>A second pass never comes: the interval outlasts every test.</summary>
    private static ContinuousDiscoveryOptions OnePass => new()
    {
        Interval = TimeSpan.FromHours(1),
        PassTimeout = TimeSpan.FromMinutes(1)
    };

    private static SerialDeviceFinder NewFinder(HeldProbe probe, string portName = PortName) => new(
        9600,
        NullUsbPortDescriptorProvider.Instance,
        portNameProvider: () => [portName],
        probeOverride: probe.RunAsync)
    {
        PortProbeHardTimeoutMs = (int)TimeSpan.FromMinutes(5).TotalMilliseconds
    };

    /// <summary>
    /// A probe that has the port open until the test ends it. Like the real one while it closes the
    /// port, it does not end because of a cancel.
    /// </summary>
    private sealed class HeldProbe
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public bool HasEnded => _ended.Task.IsCompleted;

        public void End() => _ended.TrySetResult();

        public async Task<IDeviceInfo?> RunAsync(string portName, CancellationToken cancellationToken)
        {
            _started.TrySetResult();
            await _ended.Task;
            return new DeviceInfo
            {
                Name = "Nq1",
                SerialNumber = "1219",
                ConnectionType = ConnectionType.Serial,
                PortName = portName
            };
        }
    }

    /// <summary>A serial transport whose open only records whether the probe had ended by then.</summary>
    private sealed class ConnectRig : IDisposable
    {
        private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _opens;

        public ConnectRig(HeldProbe probe, string portName = PortName)
        {
            Transport = new SerialStreamTransport(
                portName, new SerialTransportOptions { LivenessCheckInterval = TimeSpan.Zero })
            {
                Clock = Clock,

                // The time since the scan gave up counts towards the limit, and that is real time. A
                // long limit keeps a stalled machine from using it up before the connect starts.
                ProbeWaitLimit = TimeSpan.FromHours(1),
                PortPresenceProbe = _ => false,
                PortOpener = _ =>
                {
                    ProbeHadEndedAtOpen = probe.HasEnded;
                    Interlocked.Increment(ref _opens);
                    _opened.TrySetResult();
                }
            };
        }

        public SerialStreamTransport Transport { get; }

        public TimerSignalClock Clock { get; } = new();

        public int Opens => Volatile.Read(ref _opens);

        public Task Opened => _opened.Task;

        public bool ProbeHadEndedAtOpen { get; private set; }

        public Task StartAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            Transport.ConnectAsync(
                new ConnectionRetryOptions { Enabled = false, ConnectionTimeout = timeout ?? TimeSpan.FromHours(2) },
                cancellationToken);

        /// <summary>Returns once the connect waits; fails when it opens the port instead.</summary>
        public async Task WaitsForTheProbeAsync()
        {
            await Task.WhenAny(Clock.TimerCreated, Opened).WaitAsync(Budget);
            Assert.False(Opened.IsCompleted, "The connect opened the port while the probe still had it.");
        }

        public void Dispose() => Transport.Dispose();
    }

    /// <summary>A clock the test owns, which also says when something starts to wait on it.</summary>
    private sealed class TimerSignalClock : FakeTimeProvider
    {
        private readonly TaskCompletionSource _timerCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task TimerCreated => _timerCreated.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _timerCreated.TrySetResult();
            return timer;
        }
    }
}
