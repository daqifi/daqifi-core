using System;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.Discovery;
using Daqifi.Core.Tests.TestSupport;

namespace Daqifi.Core.Tests.Device.Discovery;

// The hang-simulation tests mutate process-wide state (SerialPortProbeClaims via
// ResetPortQuarantineForTests, QuarantineRetryTtlMs). A dedicated xUnit collection
// keeps them serialized relative to any other test class that joins it; xUnit
// already serializes tests WITHIN a class. Any future test class that constructs
// SerialDeviceFinder against fake wedged ports should join this collection
// (Qodo pass 5 #2).
[Collection("SerialDeviceFinder static port-claim state")]
public class SerialDeviceFinderTests
{
    // The part-number to DeviceType mapping this finder uses is covered by
    // DeviceTypeDetectorTests (issue #283).

    [Fact]
    public async Task DiscoverAsync_RaisesDiscoveryCompletedEvent()
    {
        // Arrange. The port and the probe are fakes: the finder's own list would make this test open
        // every serial port of the computer it runs on, such as one with a board in use.
        var probed = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var finder = new SerialDeviceFinder(
            9600,
            new RecordingUsbPortDescriptorProvider(_ => null),
            portNameProvider: () => new[] { "MOCK_PORT_DOES_NOT_EXIST" },
            probeOverride: (port, _) =>
            {
                probed.Enqueue(port);
                return Task.FromResult<IDeviceInfo?>(null);
            });
        var probedAtCompletion = -1;
        finder.DiscoveryCompleted += (sender, args) => probedAtCompletion = probed.Count;

        // Act
        await finder.DiscoverAsync();

        // Assert: raised, and only once the port had been probed.
        Assert.Equal(1, probedAtCompletion);
    }

    [Fact]
    public async Task DiscoverAsync_AfterDispose_ThrowsObjectDisposedException()
    {
        // Arrange
        var finder = new SerialDeviceFinder();
        finder.Dispose();

        // Act & Assert
        await Assert.ThrowsAsync<ObjectDisposedException>(() => finder.DiscoverAsync());
    }

    // --- Constructor wiring --------------------------------------------------
    //
    // The baud rate and the USB location provider are private fields with no accessor, read in
    // exactly one place: TryGetDeviceInfoAsync, the real SerialPort probe. So they can only be
    // observed through it. On macOS and Linux, SerialPort.Open() reports a device path that does
    // not exist as UnauthorizedAccessException -- the same exception as a port another process
    // holds (see SerialPortConnectException) -- so an absent path that the injected enumeration
    // still lists drives the probe down its busy-port branch without any hardware. Windows reports
    // an absent COM port as a not-found IOException instead, which never reaches that branch.

    private const string AbsentPortIsNotBusyOnWindows =
        "Windows reports an absent COM port as a not-found IOException, not the " +
        "UnauthorizedAccessException that reaches the busy-port branch.";

    [PlatformFact(TestPlatforms.Windows, because: AbsentPortIsNotBusyOnWindows)]
    public async Task DiscoverAsync_BusyPort_CarriesTheLocationKeyFromTheInjectedProvider()
    {
        // The platform default on macOS/Linux is NullUsbLocationProvider, which answers null, so
        // a key on the busy port can only have come from the provider passed to the constructor.
        var port = CreateAbsentDevicePath();
        var locationProvider = new RecordingUsbLocationProvider(_ => "Port_#0001.Hub_#0001");

        using var finder = new SerialDeviceFinder(
            9600,
            new RecordingUsbPortDescriptorProvider(_ => null),
            portNameProvider: () => new[] { port },
            usbLocationProvider: locationProvider);

        await finder.DiscoverAsync();

        var busy = Assert.Single(((IBusyPortReporter)finder).TakeBusyPortsFromLastPass());
        Assert.Equal(port, busy.PortName);
        Assert.Equal("Port_#0001.Hub_#0001", busy.LocationKey);
        Assert.Equal(new[] { port }, locationProvider.Requests);
    }

    [PlatformFact(TestPlatforms.Windows, because: AbsentPortIsNotBusyOnWindows)]
    public async Task DiscoverAsync_OpensThePortAtTheConstructorBaudRate()
    {
        // SerialPort rejects a non-positive baud rate in its constructor, before Open() is ever
        // called, so a finder given one cannot reach the busy-port branch -- while the same
        // finder given a valid rate does. A finder that dropped its baud-rate argument in favour
        // of DefaultBaudRate would report the port busy both times.
        var port = CreateAbsentDevicePath();

        using var accepted = new SerialDeviceFinder(
            115200,
            new RecordingUsbPortDescriptorProvider(_ => null),
            portNameProvider: () => new[] { port });
        using var rejected = new SerialDeviceFinder(
            -1,
            new RecordingUsbPortDescriptorProvider(_ => null),
            portNameProvider: () => new[] { port });

        await accepted.DiscoverAsync();
        await rejected.DiscoverAsync();

        Assert.Equal(port, Assert.Single(((IBusyPortReporter)accepted).TakeBusyPortsFromLastPass()).PortName);
        Assert.Empty(((IBusyPortReporter)rejected).TakeBusyPortsFromLastPass());
    }

    /// <summary>
    /// A POSIX device path checked to be absent, and shaped to survive the finder's name filter.
    /// </summary>
    private static string CreateAbsentDevicePath()
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var candidate = $"/dev/tty.daqifi-core-absent-finder-{Guid.NewGuid():N}";
            if (!System.IO.File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("Could not generate an absent device path.");
    }

    [Fact]
    public void BuildDeviceInfo_MapsStatusMessageAndLocationKey()
    {
        // BuildDeviceInfo is the pure mapping logic TryGetDeviceInfoAsync delegates to after a
        // real probe succeeds — split out specifically so this mapping (including the new
        // LocationKey field) is unit-testable with a hand-constructed status message, without
        // needing a fake serial transport (which this suite has none of).
        var statusMessage = new DaqifiOutMessage
        {
            DevicePn = "Nq1",
            DeviceSn = 12345,
            DeviceFwRev = "3.7.1"
        };

        var deviceInfo = SerialDeviceFinder.BuildDeviceInfo(statusMessage, "COM3", "Port_#0001.Hub_#0001");

        Assert.Equal("Nq1", deviceInfo.Name);
        Assert.Equal("12345", deviceInfo.SerialNumber);
        Assert.Equal("3.7.1", deviceInfo.FirmwareVersion);
        Assert.Equal(ConnectionType.Serial, deviceInfo.ConnectionType);
        Assert.Equal("COM3", deviceInfo.PortName);
        Assert.Equal("Port_#0001.Hub_#0001", deviceInfo.LocationKey);
    }

    [Fact]
    public void BuildDeviceInfo_WithFriendlyName_ReportsFriendlyNamePartNumberAndHostName()
    {
        // Issue #1092: the status reply carries friendly_device_name; discovery must not drop it.
        // Name stays the part number for compatibility.
        var statusMessage = new DaqifiOutMessage
        {
            DevicePn = "Nq1",
            DeviceSn = 1,
            DeviceFwRev = "3.8.0",
            HostName = "DAQiFi-95AC",
            FriendlyDeviceName = "Bench rig"
        };

        var deviceInfo = SerialDeviceFinder.BuildDeviceInfo(statusMessage, "COM3", null);

        Assert.Equal("Bench rig", deviceInfo.FriendlyName);
        Assert.Equal("Nq1", deviceInfo.PartNumber);
        Assert.Equal("DAQiFi-95AC", deviceInfo.HostName);
        Assert.Equal("Nq1", deviceInfo.Name);
    }

    [Fact]
    public void BuildDeviceInfo_WithoutFriendlyName_LeavesNewFieldsNull()
    {
        // proto3 reads an absent string as "", and a blank name is no name. Both become null.
        var statusMessage = new DaqifiOutMessage
        {
            DevicePn = "",
            DeviceSn = 1,
            DeviceFwRev = "3.8.0",
            FriendlyDeviceName = "   "
        };

        var deviceInfo = SerialDeviceFinder.BuildDeviceInfo(statusMessage, "COM3", null);

        Assert.Null(deviceInfo.FriendlyName);
        Assert.Null(deviceInfo.PartNumber);
        Assert.Null(deviceInfo.HostName);
    }

    [Fact]
    public void BuildDeviceInfo_WithNullLocationKey_LeavesLocationKeyNull()
    {
        // Covers the "location provider returned null / threw and the caller passed null"
        // path — e.g. macOS/Linux's NullUsbLocationProvider fallback.
        var statusMessage = new DaqifiOutMessage { DevicePn = "Nq1", DeviceSn = 1, DeviceFwRev = "3.7.1" };

        var deviceInfo = SerialDeviceFinder.BuildDeviceInfo(statusMessage, "COM3", null);

        Assert.Null(deviceInfo.LocationKey);
    }

    [Fact]
    public void BuildDeviceInfo_WithBlankDevicePn_FallsBackToPortNameAsName()
    {
        var statusMessage = new DaqifiOutMessage { DevicePn = "", DeviceSn = 1, DeviceFwRev = "3.7.1" };

        var deviceInfo = SerialDeviceFinder.BuildDeviceInfo(statusMessage, "COM3", null);

        Assert.Equal("COM3", deviceInfo.Name);
    }

    [Fact]
    public async Task DiscoverAsync_WithNonDaqifiVidPid_DoesNotProbePort()
    {
        // Closes #157: ports whose USB descriptor is NOT a known DAQiFi
        // VID/PID get filtered before any port-open / SCPI traffic. This
        // is both a correctness fix (don't talk to other vendors' devices)
        // and the dominant performance win (~5s per skipped port).
        //
        // The fake provider classifies every port as a CH340 (non-DAQiFi)
        // and tracks GetDescriptor calls. After DiscoverAsync, every
        // injected port should have been classified once and zero devices
        // returned — proving the filter ran AND that the port-probe path
        // was never reached. Inject a deterministic 3-port list so the
        // test exercises the classifier path even on CI hosts with no
        // real serial ports.
        var fakeProvider = new RecordingUsbPortDescriptorProvider(_ =>
            new UsbPortDescriptor(0x1A86, 0x7523)); // CH340, not DAQiFi

        var probed = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var finder = new SerialDeviceFinder(
            9600,
            fakeProvider,
            portNameProvider: () => new[] { "COM1", "COM2", "COM3" },
            probeOverride: (port, _) =>
            {
                probed.Enqueue(port);
                return Task.FromResult<IDeviceInfo?>(null);
            });

        var devices = await finder.DiscoverAsync(TimeSpan.FromSeconds(30));

        Assert.Empty(devices);
        Assert.Equal(3, fakeProvider.CallCount);
        Assert.Empty(probed);
    }

    [Fact]
    public async Task DiscoverAsync_WithNullDescriptor_FallsThroughToProbe()
    {
        // Cross-platform fallback: when the descriptor provider can't
        // classify a port (returns null), the legacy probe behavior is
        // preserved so we don't regress on hosts without a descriptor lookup.
        //
        // Both seams are injected so the test is deterministic on every host:
        // a fixed port list (a CI runner with zero serial ports would otherwise
        // never call the provider and pass vacuously), and a recording probe so
        // the assertion is on the port actually being probed, not merely classified.
        var fakeProvider = new RecordingUsbPortDescriptorProvider(_ => null);
        var probed = new System.Collections.Concurrent.ConcurrentBag<string>();

        using var finder = new SerialDeviceFinder(
            9600,
            fakeProvider,
            portNameProvider: () => new[] { "MOCK_PORT_DOES_NOT_EXIST" },
            probeOverride: (port, _) =>
            {
                probed.Add(port);
                return Task.FromResult<IDeviceInfo?>(null);
            });

        var devices = await finder.DiscoverAsync();

        Assert.Empty(devices);
        Assert.Equal(1, fakeProvider.CallCount);
        Assert.Equal(new[] { "MOCK_PORT_DOES_NOT_EXIST" }, probed);
    }

    [Fact]
    public async Task DiscoverAsync_WithThrowingDescriptorProvider_DoesNotAbortDiscovery()
    {
        // A custom IUsbPortDescriptorProvider that throws must NEVER take
        // down the whole discovery pass — fall through to legacy probing
        // for the port and continue with the rest of the list.
        //
        // Both seams are injected so the test is deterministic on every host:
        // a fixed port list (a CI runner with zero serial ports would otherwise
        // never call the provider and pass vacuously), and a recording probe so
        // the assertion is on the ports actually being probed after the throw,
        // not on an OperationCanceledException from a real SerialPort.Open.
        // The provider throws only for the FIRST port, so a second port that
        // still gets classified and probed is what shows the rest of the list
        // survived the throw.
        const string throwingPort = "MOCK_PORT_THROWS";
        const string laterPort = "MOCK_PORT_AFTER_THE_THROW";
        var fakeProvider = new RecordingUsbPortDescriptorProvider(port => port == throwingPort
            ? throw new InvalidOperationException("simulated provider failure")
            : null);
        var probed = new System.Collections.Concurrent.ConcurrentBag<string>();

        using var finder = new SerialDeviceFinder(
            9600,
            fakeProvider,
            portNameProvider: () => new[] { throwingPort, laterPort },
            probeOverride: (port, _) =>
            {
                probed.Add(port);
                return Task.FromResult<IDeviceInfo?>(null);
            });

        var devices = await finder.DiscoverAsync();

        Assert.Empty(devices);
        Assert.Equal(2, fakeProvider.CallCount);
        Assert.Equal(new[] { laterPort, throwingPort }, probed.OrderBy(p => p, StringComparer.Ordinal));
    }

    // --- #294: hang immunity -------------------------------------------------

    // Choosing hardTimeoutMs: a sweep waits roughly this long for its hung port, so a
    // small value keeps the test quick — but every probe, healthy ones included, is
    // dispatched through Task.Run and must be given a thread-pool thread before it can
    // complete. That handoff races Task.Delay(PortProbeHardTimeoutMs), and a probe still
    // waiting for a thread when the ceiling expires is abandoned rather than reported.
    // Under a saturated pool, thread injection is throttled to roughly one new thread per
    // second, so the handoff alone can outlast a few-hundred-ms ceiling.
    //
    // So: a test that asserts a healthy device IS discovered needs a ceiling well clear of
    // that scheduling latency — use ~2000ms, and expect the test to cost about that. A test
    // that only asserts how often a wedged port was probed can stay short, since it is not
    // depending on any probe winning the race.
    private static SerialDeviceFinder CreateFinderWithProbes(
        string[] ports,
        Func<string, CancellationToken, Task<IDeviceInfo?>> probe,
        int hardTimeoutMs,
        int? drainWaitMs = null)
    {
        var daqifiProvider = new RecordingUsbPortDescriptorProvider(_ =>
            new UsbPortDescriptor(DaqifiUsbIds.VendorId, DaqifiUsbIds.CdcProductId));
        var finder = new SerialDeviceFinder(
            9600,
            daqifiProvider,
            portNameProvider: () => ports,
            probeOverride: probe);
        finder.PortProbeHardTimeoutMs = hardTimeoutMs;
        if (drainWaitMs.HasValue)
        {
            finder.AbandonedClaimDrainWaitMs = drainWaitMs.Value;
        }
        return finder;
    }

    private static IDeviceInfo FakeDevice(string portName) => new DeviceInfo
    {
        Name = "Nq1",
        SerialNumber = "1234",
        FirmwareVersion = "1.0.0",
        ConnectionType = ConnectionType.Serial,
        PortName = portName,
        IsPowerOn = true
    };

    [Fact]
    public async Task DiscoverAsync_HungPort_TimesOutAndStillReturnsHealthyDevices()
    {
        SerialDeviceFinder.ResetPortQuarantineForTests();
        // Closes #294: a wedged CDC device hangs SerialPort.Open() forever (no
        // exception). Pre-fix, Task.WhenAll never settled and the healthy port's
        // device was never reported. The hung probe is simulated with a
        // never-completing task; the hard per-port timeout must abandon it.
        //
        // The abandonment is proved by construction, not by a clock (issue #802). COM_HUNG's
        // probe returns a TaskCompletionSource that this test never completes, so the sweep
        // cannot settle at all unless the hard timeout abandons that probe: the sweep returning
        // IS the fact. A wall-clock bound measured something else — how promptly the runner
        // dispatched Task.Delay(PortProbeHardTimeoutMs)'s continuation and the sweep's own
        // continuations off a saturated thread pool. On Windows net9 CI that added over three
        // seconds to a 2s ceiling and the 5s bound failed at 5155 ms and 5282 ms, while the
        // device assertions below passed in the same run. SweepGuard replaces it: it is a
        // hang-breaker, so a real regression fails the run instead of blocking it forever.
        var hungForever = new TaskCompletionSource<IDeviceInfo?>();
        // Guards against the fact going vacuous: if COM_HUNG is never probed, the sweep
        // settles with nothing to abandon and every assertion below still passes.
        var hungProbeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var finder = CreateFinderWithProbes(
            new[] { "COM_HUNG", "COM_OK" },
            (port, _) =>
            {
                if (port != "COM_HUNG")
                {
                    return Task.FromResult<IDeviceInfo?>(FakeDevice(port));
                }

                hungProbeStarted.TrySetResult();
                return hungForever.Task;
            },
            // 2000, not 300: the healthy probe is dispatched with Task.Run, so it has to be
            // handed a thread-pool thread before it can complete, and it races
            // Task.Delay(PortProbeHardTimeoutMs) to do it. Once the pool is saturated,
            // thread injection is throttled to roughly one new thread per second, so a
            // few-hundred-ms ceiling can expire before COM_OK's probe delegate ever starts
            // — and an unstarted probe is abandoned, leaving this assertion looking at an
            // empty collection. 300ms lost that race on CI. See the matching comment on
            // CreateFinderWithProbes.
            hardTimeoutMs: 2000);

        var devices = (await finder.DiscoverAsync().WaitAsync(SweepGuard)).ToList();

        Assert.True(hungProbeStarted.Task.IsCompleted,
            "COM_HUNG was never probed, so the sweep settled with no hung probe to abandon.");
        var device = Assert.Single(devices);
        Assert.Equal("COM_OK", device.PortName);
    }

    [Fact]
    public async Task DiscoverAsync_HungPort_HealthyDeviceEventFiresBeforeSweepSettles()
    {
        SerialDeviceFinder.ResetPortQuarantineForTests();
        // Closes #294 (event half): DeviceDiscovered must fire per-probe, not
        // after Task.WhenAll, so a hung port can't delay/silence healthy ones.
        //
        // The hard timeout is far past the wait below, so nothing but releasing the
        // hung probe at the end can settle the sweep: an event that arrives at all
        // arrived first. This used to race the event against a 1s Task.Delay, which a
        // busy thread pool lost — the healthy probe is dispatched with Task.Run.
        var hungForever = new TaskCompletionSource<IDeviceInfo?>();
        var discovered = new TaskCompletionSource<IDeviceInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var finder = CreateFinderWithProbes(
            new[] { "COM_HUNG", "COM_OK" },
            (port, _) => port == "COM_HUNG"
                ? hungForever.Task
                : Task.FromResult<IDeviceInfo?>(FakeDevice(port)),
            hardTimeoutMs: 60_000);
        finder.DeviceDiscovered += (_, args) => discovered.TrySetResult(args.DeviceInfo);

        var sweep = finder.DiscoverAsync();

        try
        {
            // An event held back until the sweep settles never arrives inside this bound.
            var device = await discovered.Task.WaitAsync(SweepGuard);
            Assert.Equal("COM_OK", device.PortName);
            Assert.False(sweep.IsCompleted,
                "Sweep settled while the hung probe was pending — hang simulation is not wired as intended.");
        }
        finally
        {
            hungForever.TrySetResult(null);
        }

        await sweep.WaitAsync(SweepGuard);
    }

    [Fact]
    public async Task DiscoverAsync_HungPort_CallerCancellationStillPropagates()
    {
        SerialDeviceFinder.ResetPortQuarantineForTests();
        // Cancelling the caller token during a hung probe must cancel the sweep,
        // not wait out the hard timeout.
        var hungForever = new TaskCompletionSource<IDeviceInfo?>();
        using var finder = CreateFinderWithProbes(
            new[] { "COM_HUNG" },
            (_, _) => hungForever.Task,
            hardTimeoutMs: 60_000);
        using var cts = new CancellationTokenSource(200);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => finder.DiscoverAsync(cancellationToken: cts.Token));
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10),
            $"Cancellation did not short-circuit the hung probe ({stopwatch.ElapsedMilliseconds}ms).");
    }

    [Fact]
    public async Task DiscoverAsync_TimeoutWithAHungPort_ReturnsTheProbesThatFinishedAsPartial()
    {
        SerialDeviceFinder.ResetPortQuarantineForTests();
        var hungForever = new TaskCompletionSource<IDeviceInfo?>();
        using var finder = CreateFinderWithProbes(
            new[] { "COM_HUNG", "COM_OK" },
            (port, _) => port == "COM_OK" ? Task.FromResult<IDeviceInfo?>(FakeDevice(port)) : hungForever.Task,
            hardTimeoutMs: 60_000);

        var devices = await finder.DiscoverAsync(TimeSpan.FromSeconds(2)).WaitAsync(SweepGuard);

        Assert.Equal("COM_OK", Assert.Single(devices).PortName);
        Assert.True(((IPartialResultReporter)finder).TakeResultsWerePartialFromLastPass());
    }

    [Fact]
    public async Task DiscoverAsync_HungPort_QuarantinedAcrossSweeps_NoThreadPileUp()
    {
        SerialDeviceFinder.ResetPortQuarantineForTests();
        // Qodo PR #295 review #1: a port whose timed-out probe is still blocked
        // must NOT be re-probed on subsequent sweeps — the desktop apps sweep
        // every 2-3s, so without quarantine a long-wedged port stacks one
        // blocked thread-pool thread per sweep. The hung probe here never
        // completes, so the second sweep must skip the port entirely.
        var hungForever = new TaskCompletionSource<IDeviceInfo?>();
        var hungProbeCalls = 0;
        using var finder = CreateFinderWithProbes(
            new[] { "COM_HUNG", "COM_OK" },
            (port, _) =>
            {
                if (port == "COM_HUNG")
                {
                    Interlocked.Increment(ref hungProbeCalls);
                    return hungForever.Task;
                }
                return Task.FromResult<IDeviceInfo?>(FakeDevice(port));
            },
            // 2000: the Assert.Single calls below need COM_OK's probe to win its race
            // against the hard timeout. Only the first sweep pays the wait — the second
            // finds the port quarantined and skips it.
            hardTimeoutMs: 2000);

        var firstSweep = (await finder.DiscoverAsync()).ToList();
        var secondSweep = (await finder.DiscoverAsync()).ToList();

        Assert.Equal("COM_OK", Assert.Single(firstSweep).PortName);
        Assert.Equal("COM_OK", Assert.Single(secondSweep).PortName);
        // <= 1, not == 1: under thread-pool contention the hung probe may not have
        // STARTED before the first sweep's hard timeout fires — the invariant under
        // test is "no pile-up" (2+ would be the regression), not "exactly once"
        // (Qodo pass 4 #2).
        Assert.True(Volatile.Read(ref hungProbeCalls) <= 1,
            $"Hung port probed {hungProbeCalls} times across two sweeps — quarantine did not hold.");
    }

    [Fact]
    public async Task DiscoverAsync_HungPort_QuarantineSurvivesFinderRecreation()
    {
        // Step-3.5 audit on PR #295: the MCP DaqifiAgent constructs and disposes a
        // fresh SerialDeviceFinder per discovery call. A per-instance quarantine
        // forgot the stuck probe every call, re-leaking one blocked thread per
        // request against the same wedged port — the dictionary is process-wide
        // (static) so the one-blocked-thread bound holds across finder instances.
        SerialDeviceFinder.ResetPortQuarantineForTests();
        var hungForever = new TaskCompletionSource<IDeviceInfo?>();
        var hungProbeCalls = 0;
        Func<string, CancellationToken, Task<IDeviceInfo?>> probe = (port, _) =>
        {
            if (port == "COM_HUNG_X")
            {
                Interlocked.Increment(ref hungProbeCalls);
                return hungForever.Task;
            }
            return Task.FromResult<IDeviceInfo?>(FakeDevice(port));
        };

        // 2000 on both: each Assert.Single needs COM_OK_X's probe to be scheduled before the
        // hard timeout fires. Only the first instance actually waits it out; the second finds
        // COM_HUNG_X quarantined and skips it.
        using (var first = CreateFinderWithProbes(new[] { "COM_HUNG_X", "COM_OK_X" }, probe, hardTimeoutMs: 2000))
        {
            Assert.Equal("COM_OK_X", Assert.Single(await first.DiscoverAsync()).PortName);
        }

        // Fresh instance, same process: the wedged port must stay quarantined.
        using (var second = CreateFinderWithProbes(new[] { "COM_HUNG_X", "COM_OK_X" }, probe, hardTimeoutMs: 2000))
        {
            Assert.Equal("COM_OK_X", Assert.Single(await second.DiscoverAsync()).PortName);
        }

        // <= 1 for the same no-pile-up reason as the cross-sweep test (Qodo pass 4 #2).
        Assert.True(Volatile.Read(ref hungProbeCalls) <= 1,
            $"Hung port probed {hungProbeCalls} times across two finder instances — static quarantine did not hold.");
    }

    [Fact]
    public async Task DiscoverAsync_QuarantineTtl_AllowsPeriodicRetry()
    {
        // Qodo pass 4 #3: if the stuck Open never completes, the port must not be
        // suppressed until process restart — after the retry TTL elapses, one fresh
        // probe is allowed per window so a recovered device re-appears.
        SerialDeviceFinder.ResetPortQuarantineForTests();
        SerialDeviceFinder.QuarantineRetryTtlMs = 100;
        try
        {
            var hungForever = new TaskCompletionSource<IDeviceInfo?>();
            var probeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reProbeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hungProbeCalls = 0;
            using var finder = CreateFinderWithProbes(
                new[] { "COM_HUNG_TTL" },
                (_, _) =>
                {
                    // Signalled separately per sweep: the test has to wait for each sweep's probe
                    // delegate to actually RUN, not merely to have been queued.
                    if (Interlocked.Increment(ref hungProbeCalls) == 1)
                    {
                        probeStarted.TrySetResult(true);
                    }
                    else
                    {
                        reProbeStarted.TrySetResult(true);
                    }

                    return hungForever.Task;
                },
                hardTimeoutMs: 60_000);

            // Each sweep is cancelled once its probe runs, which leaves the claim behind as the
            // hard timeout does. A short timeout cannot stand in for that: on a busy runner it
            // ends the sweep before the pool has started the probe, and a probe that was given up
            // before it started is never called.
            using var endFirstSweep = new CancellationTokenSource();
            var firstSweep = finder.DiscoverAsync(cancellationToken: endFirstSweep.Token);
            await probeStarted.Task.WaitAsync(SweepGuard);
            endFirstSweep.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstSweep.WaitAsync(SweepGuard));
            await Task.Delay(300); // let the TTL window lapse

            // A sweep that still finds the port quarantined ends by itself, without a probe.
            using var endSecondSweep = new CancellationTokenSource();
            var secondSweep = finder.DiscoverAsync(cancellationToken: endSecondSweep.Token);
            var reProbed = await Task.WhenAny(reProbeStarted.Task, secondSweep).WaitAsync(SweepGuard) == reProbeStarted.Task;

            Assert.True(reProbed && Volatile.Read(ref hungProbeCalls) >= 2,
                "TTL elapsed but the quarantined port was never re-probed — recovery requires app restart.");

            endSecondSweep.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => secondSweep.WaitAsync(SweepGuard));
        }
        finally
        {
            SerialDeviceFinder.ResetPortQuarantineForTests();
        }
    }

    [Fact]
    public async Task DiscoverAsync_ConcurrentFinderInstances_OnlyOneProbePerWedgedPort()
    {
        // Step-3.5 re-gate on PR #295: the check-then-act quarantine raced across
        // CONCURRENT finder instances — both passed the empty check and each leaked
        // a blocked thread on the same wedged port while the dictionary tracked only
        // one. The claim protocol reserves the port atomically (GetOrAdd) BEFORE the
        // probe starts, so exactly one probe can exist per port process-wide.
        SerialDeviceFinder.ResetPortQuarantineForTests();
        var hungForever = new TaskCompletionSource<IDeviceInfo?>();
        var hungProbeCalls = 0;
        Func<string, CancellationToken, Task<IDeviceInfo?>> probe = (port, _) =>
        {
            if (port == "COM_HUNG_CONC")
            {
                Interlocked.Increment(ref hungProbeCalls);
                return hungForever.Task;
            }
            return Task.FromResult<IDeviceInfo?>(FakeDevice(port));
        };

        // 2000: the Assert.Contains below needs at least one sweep to actually report
        // COM_OK_CONC, which means its probe has to be scheduled before that sweep's hard
        // timeout. Two concurrent sweeps make the pool contention worse, not better.
        using var finderA = CreateFinderWithProbes(new[] { "COM_HUNG_CONC", "COM_OK_CONC" }, probe, hardTimeoutMs: 2000);
        using var finderB = CreateFinderWithProbes(new[] { "COM_HUNG_CONC", "COM_OK_CONC" }, probe, hardTimeoutMs: 2000);

        var results = await Task.WhenAll(
            Task.Run(() => finderA.DiscoverAsync()),
            Task.Run(() => finderB.DiscoverAsync()));

        // Both sweeps complete; at most one probe ever touched the wedged port.
        Assert.True(Volatile.Read(ref hungProbeCalls) <= 1,
            $"Wedged port probed {hungProbeCalls} times across two CONCURRENT finder instances — the claim protocol did not hold.");
        // The healthy port is reported by at least one sweep (the loser of a
        // healthy-port claim race skips it for that sweep by design).
        Assert.Contains(results, r => r.Any(d => d.PortName == "COM_OK_CONC"));
    }

    // --- abandoned-claim drain wait -----------------------------------------
    //
    // Bench-measured on a real Nq1 (fw 3.7.2, USB, macOS): a pass that ends by
    // TIMEOUT or CALLER CANCELLATION abandons its in-flight probe but leaves the
    // claim behind with Probe.IsCompleted == false. Pre-fix, every
    // subsequent pass took the `return null` path in ~1ms (proof the port was never
    // opened — a real pass costs ~800ms) until the probe finally unwound ~490ms
    // later. A caller that retries promptly — Daqifi.Mcp's DaqifiAgent builds a
    // fresh SerialDeviceFinder per DiscoverAsync call — burned every retry inside
    // that window and concluded no device was attached.
    //
    // These tests drive the same state machine with a gated fake probe: the first
    // probe hangs until the test releases it, standing in for the uncancellable
    // native I/O that TryGetDeviceInfoAsync is unwinding.

    // Every discovery await in these tests is bounded: a regression that stops
    // DiscoverAsync from settling must fail the test, not hang CI (Qodo #454 pass 1
    // #1). Generous relative to the drain windows under test so it never fires on
    // timing jitter.
    private static readonly TimeSpan SweepGuard = TimeSpan.FromSeconds(30);

    private sealed class DrainProbe
    {
        private readonly TaskCompletionSource<IDeviceInfo?> _firstProbeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _firstProbeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        /// <summary>Completes once the abandoned first probe is genuinely in flight.</summary>
        public Task FirstProbeStarted => _firstProbeStarted.Task;

        public int Calls => Volatile.Read(ref _calls);

        /// <summary>Simulates the stuck I/O finally unwinding and releasing the claim.</summary>
        public void ReleaseFirstProbe() => _firstProbeGate.TrySetResult(null);

        public Task<IDeviceInfo?> Probe(string portName, CancellationToken cancellationToken)
        {
            // First call hangs on the gate — abandoned by the caller's pass, but
            // still holding the claim. Every later call is a healthy ~instant probe.
            if (Interlocked.Increment(ref _calls) == 1)
            {
                _firstProbeStarted.TrySetResult(true);
                return _firstProbeGate.Task;
            }

            return Task.FromResult<IDeviceInfo?>(FakeDevice(portName));
        }
    }

    /// <summary>
    /// Runs a pass that abandons its probe the way the bench runs did, and returns
    /// once that probe is confirmed in flight with its claim left behind.
    /// </summary>
    private static async Task<DrainProbe> AbandonProbeViaTimedOutPassAsync(string port)
    {
        SerialDeviceFinder.ResetPortQuarantineForTests();
        var drainProbe = new DrainProbe();
        var guard = System.Diagnostics.Stopwatch.StartNew();

        using (var first = CreateFinderWithProbes(new[] { port }, drainProbe.Probe, hardTimeoutMs: 150))
        {
            // The claim is only interesting if the probe really started and is stuck. A pass that
            // timed out before the pool had started its probe never calls it, so it takes another.
            do
            {
                Assert.True(guard.Elapsed < SweepGuard, "No pass started its probe before it timed out.");
                Assert.Empty(await first.DiscoverAsync().WaitAsync(SweepGuard));
            }
            while (!drainProbe.FirstProbeStarted.IsCompleted);
        }

        return drainProbe;
    }

    [Fact]
    public async Task DiscoverAsync_AfterTimedOutPass_WaitsForAbandonedClaimAndFindsDevice()
    {
        const string port = "COM_DRAIN_TIMEOUT";
        var drainProbe = await AbandonProbeViaTimedOutPassAsync(port);

        // Fresh finder immediately after — the one-shot MCP DaqifiAgent shape.
        using var second = CreateFinderWithProbes(
            new[] { port }, drainProbe.Probe, hardTimeoutMs: 5000, drainWaitMs: 2000);

        // The abandoned probe unwinds partway through the second pass's drain wait,
        // mirroring the measured ~490ms claim hold.
        var sweep = second.DiscoverAsync();
        await Task.Delay(150);
        drainProbe.ReleaseFirstProbe();

        var devices = (await sweep.WaitAsync(SweepGuard)).ToList();

        Assert.Equal(port, Assert.Single(devices).PortName);
        Assert.Equal(2, drainProbe.Calls);
    }

    [Fact]
    public async Task DiscoverAsync_AfterCancelledPass_WaitsForAbandonedClaimAndFindsDevice()
    {
        // Same failure, reached the other way: the bench's 200ms caller-cancellation
        // row. ProbeSafelyAsync abandons the claim before rethrowing the OCE, so the
        // next pass hits the identical stale-claim state.
        SerialDeviceFinder.ResetPortQuarantineForTests();
        const string port = "COM_DRAIN_CANCEL";
        var drainProbe = new DrainProbe();

        using (var first = CreateFinderWithProbes(new[] { port }, drainProbe.Probe, hardTimeoutMs: 60_000))
        using (var cts = new CancellationTokenSource())
        {
            // Only once the probe runs: one that was cancelled before it started leaves no claim.
            var pass = first.DiscoverAsync(cancellationToken: cts.Token);
            await drainProbe.FirstProbeStarted.WaitAsync(SweepGuard);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pass.WaitAsync(SweepGuard));
        }

        using var second = CreateFinderWithProbes(
            new[] { port }, drainProbe.Probe, hardTimeoutMs: 5000, drainWaitMs: 2000);

        var sweep = second.DiscoverAsync();
        await Task.Delay(150);
        drainProbe.ReleaseFirstProbe();

        Assert.Equal(port, Assert.Single(await sweep.WaitAsync(SweepGuard)).PortName);
    }

    [Fact]
    public async Task DiscoverAsync_AfterTimedOutPass_WithoutDrainWait_SilentlyReportsNoDevices()
    {
        // Pins the exact regression the drain wait removes: with the wait disabled
        // the follow-up pass reports "no devices" without ever reopening the port,
        // even though the device is present and the claim is about to clear.
        const string port = "COM_DRAIN_DISABLED";
        var limit = TimeSpan.FromMilliseconds(500); // the default wait is 1000 ms

        var quickest = await QuickestRun.OfAsync(limit, async () =>
        {
            var drainProbe = await AbandonProbeViaTimedOutPassAsync(port);

            using var second = CreateFinderWithProbes(
                new[] { port }, drainProbe.Probe, hardTimeoutMs: 5000, drainWaitMs: 0);

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var devices = await second.DiscoverAsync().WaitAsync(SweepGuard);
            stopwatch.Stop();

            Assert.Empty(devices);
            Assert.Equal(1, drainProbe.Calls); // port never reopened — the silent miss

            drainProbe.ReleaseFirstProbe();
            return stopwatch.Elapsed;
        });

        Assert.True(quickest < limit,
            $"Skip took {quickest.TotalMilliseconds:0}ms — expected the immediate ~1ms bail-out.");
    }

    [Fact]
    public async Task DiscoverAsync_WedgedPort_DrainWaitExpiresWithoutReProbing()
    {
        // The drain wait must not weaken the #294/#295 thread-leak bound: a probe
        // that never completes is still only ever started ONCE, and the waiting pass
        // gives up at the window rather than hanging. Nothing new is spawned — the
        // pass awaits the EXISTING probe task — so no second thread can be blocked.
        const string port = "COM_DRAIN_WEDGED";
        var drainProbe = await AbandonProbeViaTimedOutPassAsync(port);

        using var second = CreateFinderWithProbes(
            new[] { port }, drainProbe.Probe, hardTimeoutMs: 60_000, drainWaitMs: 300);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var devices = await second.DiscoverAsync().WaitAsync(SweepGuard);
        stopwatch.Stop();

        Assert.Empty(devices);
        Assert.Equal(1, drainProbe.Calls);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15),
            $"Wedged port held the pass for {stopwatch.ElapsedMilliseconds}ms — the drain wait is not bounded.");

        drainProbe.ReleaseFirstProbe();
    }

    [Fact]
    public async Task DiscoverAsync_DrainWait_IsBoundedByCallerTimeout()
    {
        // The wait is capped by the caller's own budget as well as the window, so a
        // caller asking for a fast answer still gets one (empty, as documented on
        // IDeviceFinder.DiscoverAsync) instead of blocking for the full window.
        const string port = "COM_DRAIN_BUDGET";
        var drainProbe = await AbandonProbeViaTimedOutPassAsync(port);

        using var second = CreateFinderWithProbes(
            new[] { port }, drainProbe.Probe, hardTimeoutMs: 60_000, drainWaitMs: 60_000);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var devices = await second.DiscoverAsync(TimeSpan.FromMilliseconds(250)).WaitAsync(SweepGuard);
        stopwatch.Stop();

        Assert.Empty(devices);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15),
            $"Caller timeout of 250ms was overrun by {stopwatch.ElapsedMilliseconds}ms — the drain wait ignores the caller's budget.");

        drainProbe.ReleaseFirstProbe();
    }

    [Fact]
    public async Task DiscoverAsync_DrainWait_DoesNotDelayOtherPortsOnTheSameSweep()
    {
        // One draining port must not hold up the rest of the sweep: probes run
        // concurrently and DeviceDiscovered fires per-probe (#294), so a healthy
        // port on the same pass reports while the drain wait is still pending.
        // This is the UNDER-capacity case (2 ports, MaxParallelProbes is 4) — see
        // MoreDrainingPortsThanProbeSlots for the case that actually contends.
        const string draining = "COM_DRAIN_MIXED";
        const string healthy = "COM_OK_MIXED";
        var drainProbe = await AbandonProbeViaTimedOutPassAsync(draining);

        using var second = CreateFinderWithProbes(
            new[] { draining, healthy },
            (p, ct) => p == draining ? drainProbe.Probe(p, ct) : Task.FromResult<IDeviceInfo?>(FakeDevice(p)),
            hardTimeoutMs: 5000,
            drainWaitMs: 60_000);

        var reported = new TaskCompletionSource<IDeviceInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        second.DeviceDiscovered += (_, args) =>
        {
            if (args.DeviceInfo.PortName == healthy)
            {
                reported.TrySetResult(args.DeviceInfo);
            }
        };

        var sweep = second.DiscoverAsync();
        var winner = await Task.WhenAny(reported.Task, Task.Delay(15_000));
        Assert.Same(reported.Task, winner);

        drainProbe.ReleaseFirstProbe();
        Assert.Contains(await sweep.WaitAsync(SweepGuard), d => d.PortName == healthy);
    }

    /// <summary>
    /// Multi-port variant of <see cref="DrainProbe"/>: the FIRST probe of each named
    /// port hangs on a shared gate, so a whole sweep's worth of ports can be left
    /// abandoned-and-draining at once. Any later probe of the same port succeeds.
    /// </summary>
    private sealed class MultiDrainProbe
    {
        private readonly TaskCompletionSource<IDeviceInfo?> _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _firstProbeSeen = new();
        private readonly string[] _drainPorts;

        public MultiDrainProbe(string[] drainPorts) => _drainPorts = drainPorts;

        public void ReleaseAll() => _gate.TrySetResult(null);

        public Task<IDeviceInfo?> Probe(string portName, CancellationToken cancellationToken)
        {
            if (Array.IndexOf(_drainPorts, portName) >= 0 && _firstProbeSeen.TryAdd(portName, 0))
            {
                return _gate.Task;
            }

            return Task.FromResult<IDeviceInfo?>(FakeDevice(portName));
        }
    }

    [Fact]
    public async Task DiscoverAsync_MoreDrainingPortsThanProbeSlots_StillProbesHealthyPortPromptly()
    {
        // Qodo #454 pass 1 #2: DiscoverAsync used to hold a probeGate slot across the
        // WHOLE ProbeSafelyAsync call, so a drain wait — which opens no port and only
        // awaits an already-running task — still consumed one of the MaxParallelProbes
        // (4) slots. A pass whose predecessor timed out with every slot busy could
        // therefore park every slot on drain waits and starve a healthy port for the
        // full window. The gate is now taken around the port open only.
        //
        // Sized from the cap rather than hard-coded, so raising MaxParallelProbes
        // can't quietly leave this test under-subscribed and no longer contending.
        SerialDeviceFinder.ResetPortQuarantineForTests();
        var drainPorts = Enumerable
            .Range(1, SerialDeviceFinder.MaxParallelProbes + 1)
            .Select(i => $"COM_SLOT_{i}")
            .ToArray();
        const string healthy = "COM_SLOT_OK";
        var probes = new MultiDrainProbe(drainPorts);

        // Pass 1: every drain port hangs and is abandoned by the hard timeout.
        using (var first = CreateFinderWithProbes(drainPorts, probes.Probe, hardTimeoutMs: 200))
        {
            Assert.Empty(await first.DiscoverAsync().WaitAsync(SweepGuard));
        }

        // Pass 2: all five are inside a deliberately long drain window, and the
        // healthy port is last in the port list — worst case for slot starvation.
        using var second = CreateFinderWithProbes(
            [.. drainPorts, healthy], probes.Probe, hardTimeoutMs: 5000, drainWaitMs: 60_000);

        var reported = new TaskCompletionSource<IDeviceInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        second.DeviceDiscovered += (_, args) =>
        {
            if (args.DeviceInfo.PortName == healthy)
            {
                reported.TrySetResult(args.DeviceInfo);
            }
        };

        var sweep = second.DiscoverAsync();

        // Pre-fix this waited out the whole drain window; now it needs only a slot.
        var winner = await Task.WhenAny(reported.Task, Task.Delay(15_000));
        Assert.Same(reported.Task, winner);

        probes.ReleaseAll();
        Assert.Contains(await sweep.WaitAsync(SweepGuard), d => d.PortName == healthy);
    }

    private sealed class RecordingUsbPortDescriptorProvider : IUsbPortDescriptorProvider
    {
        private readonly Func<string, UsbPortDescriptor?> _classifier;
        private int _callCount;
        public RecordingUsbPortDescriptorProvider(Func<string, UsbPortDescriptor?> classifier)
            => _classifier = classifier;
        public int CallCount => Volatile.Read(ref _callCount);
        public UsbPortDescriptor? GetDescriptor(string portName)
        {
            Interlocked.Increment(ref _callCount);
            return _classifier(portName);
        }
    }

    private sealed class RecordingUsbLocationProvider : IUsbLocationProvider
    {
        private readonly Func<string, string?> _resolver;
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _requests = new();
        public RecordingUsbLocationProvider(Func<string, string?> resolver) => _resolver = resolver;

        /// <summary>Every port the finder asked about, in order.</summary>
        public string[] Requests => _requests.ToArray();

        public string? GetLocationKey(string portNameOrDevicePath)
        {
            _requests.Enqueue(portNameOrDevicePath);
            return _resolver(portNameOrDevicePath);
        }
    }
}
