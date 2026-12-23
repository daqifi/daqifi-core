using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Device.Discovery;
using Daqifi.Core.Tests.TestSupport;

namespace Daqifi.Core.Tests.Device.Discovery;

/// <summary>
/// Issue #1098: on macOS and Linux, a port that another program holds opens without an error, so
/// the probe shared it with that program, found the device only some of the time and never
/// reported the port as busy. The finder now asks which processes hold the port first.
/// </summary>
/// <remarks>
/// The probe seam here stands in for the real open: a probe that runs means the port was opened.
/// </remarks>
[Collection("SerialDeviceFinder static port-claim state")]
public class SerialDeviceFinderHeldPortTests
{
    private const string Port = "/dev/cu.usbmodem1101";
    private static readonly SerialPortHolder Cat = new() { ProcessId = 4242, ProcessName = "cat" };

    [Fact]
    public async Task DiscoverAsync_APortAnotherProcessHolds_IsReportedBusyWithItsHoldersAndNeverOpened()
    {
        var probed = new ConcurrentBag<string>();
        var locations = new StubLocationProvider(_ => "loc-1");
        using var finder = NewFinder(
            new[] { Port },
            new FakeHolderProvider(_ => new[] { Cat }),
            probed,
            locations);

        var devices = await finder.DiscoverAsync();

        Assert.Empty(devices);
        Assert.Empty(probed);
        var busy = Assert.Single(((IBusyPortReporter)finder).TakeBusyPortsFromLastPass());
        Assert.Equal(Port, busy.PortName);
        Assert.Equal("loc-1", busy.LocationKey);
        Assert.Equal(new[] { Cat }, busy.Holders);
    }

    [Fact]
    public async Task DiscoverAsync_AHeldPort_IsReportedBusyOnEveryPass()
    {
        // The issue's acceptance check: with cat holding the port, six passes must each report it
        // busy, and none may open it. Before the fix the probe shared the port, so it was found
        // in some passes, missed in others, and never reported busy.
        var probed = new ConcurrentBag<string>();
        using var finder = NewFinder(new[] { Port }, new FakeHolderProvider(_ => new[] { Cat }), probed);

        for (var pass = 0; pass < 6; pass++)
        {
            await finder.DiscoverAsync();
            var busy = Assert.Single(((IBusyPortReporter)finder).TakeBusyPortsFromLastPass());
            Assert.Equal(Port, busy.PortName);
        }

        Assert.Empty(probed);
    }

    [Fact]
    public async Task DiscoverAsync_AFreePort_IsProbedAndItsDeviceFound()
    {
        var probed = new ConcurrentBag<string>();
        using var finder = NewFinder(new[] { Port }, new FakeHolderProvider(_ => Array.Empty<SerialPortHolder>()), probed);

        var devices = await finder.DiscoverAsync();

        Assert.Equal(Port, Assert.Single(devices).PortName);
        Assert.Equal(new[] { Port }, probed);
        Assert.Empty(((IBusyPortReporter)finder).TakeBusyPortsFromLastPass());
    }

    [Fact]
    public async Task DiscoverAsync_WhenTheHoldersAreUnknown_ProbesAsBefore()
    {
        // Windows, an unsupported platform, or lsof missing: no answer is not "busy".
        var probed = new ConcurrentBag<string>();
        using var finder = NewFinder(new[] { Port }, new FakeHolderProvider(_ => null), probed);

        var devices = await finder.DiscoverAsync();

        Assert.Single(devices);
        Assert.Equal(new[] { Port }, probed);
    }

    [Fact]
    public async Task DiscoverAsync_WhenTheHolderLookupThrows_ProbesAsBefore()
    {
        var probed = new ConcurrentBag<string>();
        using var finder = NewFinder(
            new[] { Port },
            new FakeHolderProvider(_ => throw new InvalidOperationException("simulated lookup failure")),
            probed);

        var devices = await finder.DiscoverAsync();

        Assert.Single(devices);
        Assert.Equal(new[] { Port }, probed);
    }

    [Fact]
    public async Task DiscoverAsync_OneHeldPortAndOneFreePort_ProbesOnlyTheFreeOne()
    {
        const string freePort = "/dev/cu.usbmodem2201";
        var probed = new ConcurrentBag<string>();
        using var finder = NewFinder(
            new[] { Port, freePort },
            new FakeHolderProvider(p => p == Port ? new[] { Cat } : Array.Empty<SerialPortHolder>()),
            probed);

        var devices = await finder.DiscoverAsync();

        Assert.Equal(freePort, Assert.Single(devices).PortName);
        Assert.Equal(new[] { freePort }, probed);
        Assert.Equal(Port, Assert.Single(((IBusyPortReporter)finder).TakeBusyPortsFromLastPass()).PortName);
    }

    [Fact]
    public async Task DiscoverAsync_CancelledDuringTheHolderLookup_NeverOpensTheFreePort()
    {
        // The lookup takes no token and can run for up to a second. The real probe opens the port
        // and raises DTR before its first cancellable wait, so a caller who cancelled during the
        // lookup would still have touched the device.
        using var cts = new CancellationTokenSource();
        using var lookupReturned = new ManualResetEventSlim();
        var probed = new ConcurrentBag<string>();
        using var finder = NewFinder(
            new[] { Port },
            new FakeHolderProvider(_ =>
            {
                cts.Cancel();
                lookupReturned.Set();
                return Array.Empty<SerialPortHolder>();
            }),
            probed);

        var thrown = await Record.ExceptionAsync(() => finder.DiscoverAsync(cancellationToken: cts.Token));

        Assert.True(thrown is null or OperationCanceledException, $"unexpected {thrown}");
        Assert.True(lookupReturned.Wait(TimeSpan.FromSeconds(15)), "the holder lookup never ran");
        // The probe would run on the lookup's thread right after it returns, possibly after
        // DiscoverAsync has already surfaced the cancellation; give it ample time to show up.
        Assert.False(SpinWait.SpinUntil(() => !probed.IsEmpty, TimeSpan.FromMilliseconds(500)), "the port was probed");
    }

    [Fact]
    public async Task DiscoverAsync_AHolderLookupThatOutlivesTheHardTimeout_NeverOpensThePortAfterDiscoveryReturns()
    {
        // A slow /proc scan can finish after discovery has given up on the port and returned. The
        // caller may be connecting to the device by then, so the late lookup must not go on to
        // open the port and raise DTR. Nothing cancels the pass here; only the deadline passes.
        const string slowPort = "/dev/cu.usbmodem3301";
        using var gate = new ManualResetEventSlim();
        using var lookupReturned = new ManualResetEventSlim();
        var probed = new ConcurrentBag<string>();
        using var finder = NewFinder(
            new[] { slowPort },
            new FakeHolderProvider(_ =>
            {
                gate.Wait(TimeSpan.FromSeconds(10));
                lookupReturned.Set();
                return Array.Empty<SerialPortHolder>();
            }),
            probed);
        finder.PortProbeHardTimeoutMs = 150;

        try
        {
            var devices = await finder.DiscoverAsync();
            Assert.Empty(devices);
        }
        finally
        {
            gate.Set();
        }

        Assert.True(lookupReturned.Wait(TimeSpan.FromSeconds(15)), "the holder lookup never returned");
        Assert.False(SpinWait.SpinUntil(() => !probed.IsEmpty, TimeSpan.FromMilliseconds(500)), "the port was probed");
    }

    [Fact]
    public async Task ContinuousDiscovery_AHeldPort_IsInThePassReportWithTheHolderName()
    {
        // What an app shows: "cat (PID 4242) has this port open", from Core rather than from a
        // check of its own.
        var reports = new BlockingCollection<DiscoveryPassReport>();
        var inner = NewFinder(new[] { Port }, new FakeHolderProvider(_ => new[] { Cat }), new ConcurrentBag<string>());
        using var continuous = new ContinuousDeviceFinder(inner, new ContinuousDiscoveryOptions
        {
            Interval = TimeSpan.FromMilliseconds(10),
            PassTimeout = TimeSpan.FromSeconds(5),
            Progress = new DirectProgress(reports.Add)
        });

        continuous.Start();
        Assert.True(reports.TryTake(out var report, TimeSpan.FromSeconds(10)), "no pass was reported");
        await continuous.StopAsync();

        Assert.Equal(DiscoveryPassOutcome.Completed, report.Outcome);
        var busy = Assert.Single(report.BusyPorts);
        Assert.Equal(Port, busy.PortName);
        Assert.Equal(new[] { Cat }, busy.Holders);
    }

    [Fact]
    public void ToPublicBusyPorts_OnePortReportedTwice_IsListedOnceWithItsHoldersMerged()
    {
        // AllTransportsDeviceFinder concatenates every transport's busy ports, and the Windows
        // failed-open path records no holders, so one port can arrive twice with different detail.
        var screen = new SerialPortHolder { ProcessId = 77, ProcessName = "screen" };
        var busy = ContinuousDeviceFinder.ToPublicBusyPorts(new[]
        {
            new BusyPort("/dev/cu.b", null, new[] { Cat }),
            new BusyPort("/dev/cu.a", null),
            new BusyPort("/dev/CU.B", "loc", new[] { Cat, screen }),
        });

        Assert.Equal(new[] { "/dev/cu.a", "/dev/cu.b" }, busy.Select(b => b.PortName));
        Assert.Empty(busy[0].Holders);
        Assert.Equal(new[] { Cat, screen }, busy[1].Holders);
    }

    [Fact]
    public void ToPublicBusyPorts_WithNothingToReport_IsEmpty()
    {
        Assert.Empty(ContinuousDeviceFinder.ToPublicBusyPorts(null));
        Assert.Empty(ContinuousDeviceFinder.ToPublicBusyPorts(Array.Empty<BusyPort>()));
    }

    [Fact]
    public void DiscoveryPassReport_WithoutBusyPorts_EqualsAReportThatNeverSetThem()
    {
        // Record equality compares the list by reference, so an empty list must not make two
        // otherwise identical reports differ.
        var plain = new DiscoveryPassReport
        {
            Outcome = DiscoveryPassOutcome.Completed,
            DevicesSeen = 0,
            NewDevices = 0,
            MetadataUpdates = 0,
            LostDevices = 0,
            LiveDeviceCount = 0,
            NextPassDelay = TimeSpan.Zero
        };

        Assert.Empty(plain.BusyPorts);
        Assert.Equal(plain, plain with { BusyPorts = new List<BusySerialPort>() });
    }

    private static SerialDeviceFinder NewFinder(
        string[] ports,
        ISerialPortHolderProvider holders,
        ConcurrentBag<string> probed,
        IUsbLocationProvider? locations = null)
        => new(
            9600,
            new StubDescriptorProvider(),
            portNameProvider: () => ports,
            usbLocationProvider: locations ?? new StubLocationProvider(_ => null),
            probeOverride: (port, _) =>
            {
                probed.Add(port);
                return Task.FromResult<IDeviceInfo?>(new DeviceInfo
                {
                    Name = "Nq1",
                    SerialNumber = port,
                    ConnectionType = ConnectionType.Serial,
                    PortName = port,
                    IsPowerOn = true
                });
            },
            portHolderProvider: holders);

    private sealed class FakeHolderProvider(Func<string, IReadOnlyList<SerialPortHolder>?> holders)
        : ISerialPortHolderProvider
    {
        public IReadOnlyList<SerialPortHolder>? GetHolders(string portName) => holders(portName);
    }

    private sealed class StubDescriptorProvider : IUsbPortDescriptorProvider
    {
        public UsbPortDescriptor? GetDescriptor(string portName)
            => new UsbPortDescriptor(DaqifiUsbIds.VendorId, DaqifiUsbIds.CdcProductId);
    }

    private sealed class StubLocationProvider(Func<string, string?> resolve) : IUsbLocationProvider
    {
        public string? GetLocationKey(string portNameOrDevicePath) => resolve(portNameOrDevicePath);
    }

    private sealed class DirectProgress(Action<DiscoveryPassReport> report) : IProgress<DiscoveryPassReport>
    {
        public void Report(DiscoveryPassReport value) => report(value);
    }
}
