using System.Diagnostics;
using System.Net;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;
using Daqifi.Core.Tests.TestSupport;

namespace Daqifi.Core.Tests.Device.Discovery;

public class ContinuousDeviceFinderTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);

    private static DeviceInfo Wifi(string mac, string sn = "SN", string name = "wifi", IPAddress? ip = null, int port = 9760)
        => new()
        {
            ConnectionType = ConnectionType.Wifi,
            MacAddress = mac,
            SerialNumber = sn,
            Name = name,
            IpAddress = ip,
            Port = port
        };

    private static DeviceInfo Serial(string sn, string port = "COM3", string name = "serial")
        => new()
        {
            ConnectionType = ConnectionType.Serial,
            SerialNumber = sn,
            PortName = port,
            Name = name
        };

    private static DeviceInfo SerialAt(string sn, string port, string? location)
        => new()
        {
            ConnectionType = ConnectionType.Serial,
            SerialNumber = sn,
            PortName = port,
            Name = "serial",
            LocationKey = location
        };

    private static BusyPort[] Busy(string port, string? location = null)
        => new[] { new BusyPort(port, location) };

    private static ContinuousDeviceFinder NewFinder(
        IDeviceFinder inner,
        int missThreshold = 2,
        Func<IDeviceInfo, string>? identitySelector = null,
        bool leaveInnerFinderOpen = false)
        => new(inner, new ContinuousDiscoveryOptions
        {
            MissThreshold = missThreshold,
            IdentitySelector = identitySelector,
            LeaveInnerFinderOpen = leaveInnerFinderOpen,
            // Tiny cadence keeps the loop tests responsive without relying on wall-clock sleeps.
            Interval = TimeSpan.FromMilliseconds(10),
            PassTimeout = TimeSpan.FromMilliseconds(50)
        });

    [Fact]
    public async Task StartedInAnExclusiveOperation_ItsHandlersWaitForTheOperationThatRunsLater()
    {
        using var device = new DaqifiStreamingDevice("Held", new TcpStreamTransport(IPAddress.Loopback, 9760));
        var inner = new GatedDeviceFinder { Finds = [Wifi("AA:BB")] };
        await using var finder = NewFinder(inner);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        finder.DeviceDiscovered += (_, _) =>
            asked.TrySetResult(device.RunExclusiveAsync(_ => Task.FromResult(release.Task.IsCompleted)));

        await device.RunExclusiveAsync(_ =>
        {
            finder.Start();
            return Task.CompletedTask;
        });

        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var other = device.RunExclusiveAsync(async _ =>
        {
            holding.SetResult();
            await release.Task;
        });
        await holding.Task;

        try
        {
            inner.ReleaseFirstPass();
            await asked.Task.WaitAsync(WaitTimeout);
        }
        finally
        {
            release.SetResult();
        }

        await other;
        Assert.True(await await asked.Task, "The handler's operation ran while another one held the device.");
    }

    #region Busy ports (issue #532)

    [Fact]
    public void Reconcile_DeviceOnABusyPort_IsNotLost()
    {
        // The reported bug: keep discovery running next to a device you are using, and the
        // device you are using disappears. Its port is still there -- your own process just has
        // it open, so the probe cannot ask it anything and answers exactly as it would for an
        // empty port.
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 2);
        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        finder.Reconcile(new[] { Serial("SN-1", port: "COM3") });

        // Several passes where the probe cannot open COM3. Well past MissThreshold.
        for (var i = 0; i < 5; i++)
        {
            finder.Reconcile(Array.Empty<IDeviceInfo>(), Busy("COM3"));
        }

        Assert.Empty(lost);
        Assert.Single(finder.Devices);
    }

    [Fact]
    public void Reconcile_DeviceWhosePortIsGone_IsStillLost()
    {
        // The control, and the one that matters most: the fix must not make devices immortal.
        // A real removal takes the port out of enumeration, so no busy report mentions it.
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 2);
        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        finder.Reconcile(new[] { Serial("SN-1", port: "COM3") });

        // Another port is busy; COM3 is simply absent.
        finder.Reconcile(Array.Empty<IDeviceInfo>(), Busy("COM9"));
        finder.Reconcile(Array.Empty<IDeviceInfo>(), Busy("COM9"));

        Assert.Single(lost);
        Assert.Equal("SN-1", lost[0].SerialNumber);
        Assert.Empty(finder.Devices);
    }

    [Fact]
    public void Reconcile_BusyPortMatching_IsCaseInsensitive()
    {
        // Windows COM names are case-insensitive, and the busy report is whatever string the
        // platform handed back. A case difference must not resurrect the original bug.
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 2);
        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        finder.Reconcile(new[] { Serial("SN-1", port: "COM3") });
        finder.Reconcile(Array.Empty<IDeviceInfo>(), Busy("com3"));
        finder.Reconcile(Array.Empty<IDeviceInfo>(), Busy("com3"));

        Assert.Empty(lost);
    }

    [Fact]
    public void Reconcile_BusyPortRescue_DoesNotStopAGenuineLossLater()
    {
        // A device held open for a while and then genuinely unplugged must still be reported
        // lost -- the rescue suppresses the miss, it does not latch the device as present.
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 2);
        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        finder.Reconcile(new[] { Serial("SN-1", port: "COM3") });
        finder.Reconcile(Array.Empty<IDeviceInfo>(), Busy("COM3"));
        finder.Reconcile(Array.Empty<IDeviceInfo>(), Busy("COM3"));
        Assert.Empty(lost);

        // Unplugged: the port stops enumerating, so it stops being reported busy.
        finder.Reconcile(Array.Empty<IDeviceInfo>());
        finder.Reconcile(Array.Empty<IDeviceInfo>());

        Assert.Single(lost);
    }

    [Fact]
    public void Reconcile_WithNoBusyReport_BehavesExactlyAsBefore()
    {
        // A finder that cannot report busy ports (WiFi, or any third-party IDeviceFinder) passes
        // null, and nothing about the existing miss accounting changes.
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 2);
        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        finder.Reconcile(new[] { Serial("SN-1", port: "COM3") });
        finder.Reconcile(Array.Empty<IDeviceInfo>());
        finder.Reconcile(Array.Empty<IDeviceInfo>());

        Assert.Single(lost);
    }

    [Fact]
    public void Reconcile_PortNameReusedByADifferentDevice_StillReportsTheOriginalLost()
    {
        // An OS port name is a lease, not an identity. Unplug SN-1 and the next device along can
        // be handed COM3; if something holds that new port open, matching on the name alone would
        // keep SN-1 reported as present for as long as the name stayed occupied -- a device made
        // immortal, which is exactly what the rescue must not cause.
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 2);
        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        finder.Reconcile(new[] { SerialAt("SN-1", port: "COM3", location: "usb:1-1.2") });

        // COM3 is busy again -- but it is a DIFFERENT physical port now.
        finder.Reconcile(Array.Empty<IDeviceInfo>(), Busy("COM3", "usb:1-4.1"));
        finder.Reconcile(Array.Empty<IDeviceInfo>(), Busy("COM3", "usb:1-4.1"));

        Assert.Single(lost);
        Assert.Equal("SN-1", lost[0].SerialNumber);
    }

    [Fact]
    public void Reconcile_SameLocationStillBusy_IsStillRescued()
    {
        // The complement, so the location check cannot become "never rescue": the same physical
        // port, still held by the caller's own app, must keep the device in the live set.
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 2);
        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        finder.Reconcile(new[] { SerialAt("SN-1", port: "COM3", location: "usb:1-1.2") });
        finder.Reconcile(Array.Empty<IDeviceInfo>(), Busy("COM3", "usb:1-1.2"));
        finder.Reconcile(Array.Empty<IDeviceInfo>(), Busy("COM3", "usb:1-1.2"));

        Assert.Empty(lost);
    }

    [Fact]
    public void Reconcile_WhenALocationIsUnknown_FallsBackToThePortName()
    {
        // A platform that cannot place the port degrades to name matching rather than losing the
        // rescue entirely -- never worse than before locations were carried.
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 2);
        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        finder.Reconcile(new[] { SerialAt("SN-1", port: "COM3", location: null) });
        finder.Reconcile(Array.Empty<IDeviceInfo>(), Busy("COM3", "usb:1-4.1"));
        finder.Reconcile(Array.Empty<IDeviceInfo>(), Busy("COM3", "usb:1-4.1"));

        Assert.Empty(lost);
    }

    [Fact]
    public void Reconcile_AConfirmingReportIsNotHiddenByANameOnlyOneForTheSamePort()
    {
        // The composite finder aggregates across transports, so ONE port name can now be reported
        // more than once in a pass. Returning on the first match let a report that happened to
        // carry no location downgrade the device to the bounded name-only path, even though a
        // second report confirmed the location outright. Order is deliberate: the weaker report
        // comes first, which is the only order in which the bug shows.
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 2);
        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        finder.Reconcile(new[] { SerialAt("SN-1", port: "COM3", location: "usb:1-1.2") });

        var reports = new[]
        {
            new BusyPort("COM3", null),          // weaker, and seen first
            new BusyPort("COM3", "usb:1-1.2"),   // confirms the location
        };

        // Past MaxWeakBusyRescues: only a LocationConfirmed classification survives this long.
        for (var i = 0; i < 40; i++)
        {
            finder.Reconcile(Array.Empty<IDeviceInfo>(), reports);
        }

        Assert.Empty(lost);
    }

    [Fact]
    public void Reconcile_ARescueClearsTheConsecutiveMissCount()
    {
        // MissThreshold counts CONSECUTIVE misses, and the default of 2 exists to tolerate one
        // dropped response. A rescue is explicitly not a miss, so a stale count surviving one
        // silently voided that tolerance: miss, rescue, miss fired DeviceLost after a single real
        // miss FOLLOWING a pass in which the device was affirmatively confirmed present.
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 2);
        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        finder.Reconcile(new[] { SerialAt("SN-1", port: "COM3", location: "usb:1-1.2") });

        finder.Reconcile(Array.Empty<IDeviceInfo>());                          // miss 1
        finder.Reconcile(Array.Empty<IDeviceInfo>(), Busy("COM3", "usb:1-1.2")); // rescued
        finder.Reconcile(Array.Empty<IDeviceInfo>());                          // miss 1 again

        Assert.Empty(lost);

        // And the tolerance is restored rather than merely deferred: it still takes a FULL
        // threshold of consecutive misses from here.
        finder.Reconcile(Array.Empty<IDeviceInfo>());
        Assert.Single(lost);
    }

    [Fact]
    public void Reconcile_AContradictedConfirmationRescuesNothing()
    {
        // A confirming report does not get to short-circuit the scan. One reporter places this
        // port where the device is; another places it somewhere else. Because the confirmed path
        // is UNBOUNDED, accepting it on contradictory evidence keeps an absent device alive
        // forever, while declining costs a miss the threshold absorbs. Order matters: the
        // confirming report comes first, which is the order an early return would have accepted.
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 2);
        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        finder.Reconcile(new[] { SerialAt("SN-1", port: "COM3", location: "usb:1-1.2") });

        var reports = new[]
        {
            new BusyPort("COM3", "usb:1-1.2"),   // confirms, and is seen FIRST
            new BusyPort("COM3", "usb:9-9.9"),   // contradicts it
        };

        finder.Reconcile(Array.Empty<IDeviceInfo>(), reports);
        finder.Reconcile(Array.Empty<IDeviceInfo>(), reports);

        Assert.Single(lost);
    }

    [Fact]
    public void Reconcile_AContradictedReportRescuesNothing()
    {
        // One reporter positively places this port somewhere the device is not. Combined with a
        // name-only report that is merely uninformative, the evidence is contradictory, and the
        // fail-safe reading of a contradiction is to rescue nothing rather than fall back to the
        // weakest claim available.
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 2);
        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        finder.Reconcile(new[] { SerialAt("SN-1", port: "COM3", location: "usb:1-1.2") });

        var reports = new[]
        {
            new BusyPort("COM3", null),
            new BusyPort("COM3", "usb:9-9.9"),   // a different physical position
        };

        finder.Reconcile(Array.Empty<IDeviceInfo>(), reports);
        finder.Reconcile(Array.Empty<IDeviceInfo>(), reports);

        Assert.Single(lost);
    }

    [Fact]
    public void Reconcile_NameOnlyRescue_IsBounded()
    {
        // A name-only match is not evidence about the DEVICE -- an OS port name is a lease, and
        // neither side offered a location to check it against. Left unbounded, a removed device
        // whose name stayed occupied would never be reported lost: the exact failure this whole
        // mechanism must not cause. Past the bound it falls back to ordinary miss counting.
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 2);
        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        finder.Reconcile(new[] { SerialAt("SN-1", port: "COM3", location: null) });

        for (var i = 0; i < 40; i++)
        {
            finder.Reconcile(Array.Empty<IDeviceInfo>(), Busy("COM3"));
        }

        Assert.Single(lost);
        Assert.Equal("SN-1", lost[0].SerialNumber);
    }

    [Fact]
    public void Reconcile_LocationConfirmedRescue_IsNotBounded()
    {
        // The complement, and the reason a blanket cap was the wrong fix: the case this exists
        // for -- your own app holding the device it is using -- has no time limit. With the
        // location agreeing there IS evidence about the physical port, so it holds indefinitely.
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 2);
        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        finder.Reconcile(new[] { SerialAt("SN-1", port: "COM3", location: "usb:1-1.2") });

        for (var i = 0; i < 200; i++)
        {
            finder.Reconcile(Array.Empty<IDeviceInfo>(), Busy("COM3", "usb:1-1.2"));
        }

        Assert.Empty(lost);
    }

    [Fact]
    public void Reconcile_ARealSighting_ResetsTheWeakRescueBudget()
    {
        // The budget is about consecutive unverifiable passes. Actually seeing the device proves
        // it is there, so a later spell of name-only rescues starts from scratch rather than
        // inheriting an old tally and evicting a present device early.
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 2);
        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        var device = SerialAt("SN-1", port: "COM3", location: null);
        finder.Reconcile(new[] { device });

        for (var i = 0; i < 15; i++)
        {
            finder.Reconcile(Array.Empty<IDeviceInfo>(), Busy("COM3"));
        }
        Assert.Empty(lost);

        finder.Reconcile(new[] { device });          // probed successfully again

        for (var i = 0; i < 15; i++)
        {
            finder.Reconcile(Array.Empty<IDeviceInfo>(), Busy("COM3"));
        }

        Assert.Empty(lost);
    }

    #endregion

    #region Constructor / options validation

    [Fact]
    public void Constructor_NullFinder_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new ContinuousDeviceFinder(null!));
    }

    [Fact]
    public void Constructor_NullOptions_UsesDefaults()
    {
        using var finder = new ContinuousDeviceFinder(new StubDeviceFinder());
        Assert.False(finder.IsRunning);
        Assert.Empty(finder.Devices);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_MissThresholdBelowOne_Throws(int missThreshold)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ContinuousDeviceFinder(
            new StubDeviceFinder(), new ContinuousDiscoveryOptions { MissThreshold = missThreshold }));
    }

    [Fact]
    public void Constructor_NonPositivePassTimeout_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ContinuousDeviceFinder(
            new StubDeviceFinder(), new ContinuousDiscoveryOptions { PassTimeout = TimeSpan.Zero }));
    }

    [Fact]
    public void Constructor_NegativeInterval_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ContinuousDeviceFinder(
            new StubDeviceFinder(), new ContinuousDiscoveryOptions { Interval = TimeSpan.FromSeconds(-1) }));
    }

    #endregion

    #region Reconcile: dedup + discovery

    [Fact]
    public void Reconcile_NewDevice_RaisesDiscoveredAndAddsToLiveSet()
    {
        using var finder = NewFinder(new StubDeviceFinder());
        var discovered = new List<IDeviceInfo>();
        finder.DeviceDiscovered += (_, e) => discovered.Add(e.DeviceInfo);

        var device = Wifi("AA:BB:CC:DD:EE:01");
        finder.Reconcile(new[] { device });

        Assert.Single(discovered);
        Assert.Same(device, discovered[0]);
        Assert.Single(finder.Devices);
        Assert.Same(device, finder.Devices[0]);
    }

    [Fact]
    public void Reconcile_SameDeviceAcrossPasses_RaisesDiscoveredOnce()
    {
        using var finder = NewFinder(new StubDeviceFinder());
        var discovered = new List<IDeviceInfo>();
        finder.DeviceDiscovered += (_, e) => discovered.Add(e.DeviceInfo);

        finder.Reconcile(new[] { Wifi("AA:BB:CC:DD:EE:01") });
        finder.Reconcile(new[] { Wifi("AA:BB:CC:DD:EE:01") });
        finder.Reconcile(new[] { Wifi("AA:BB:CC:DD:EE:01") });

        Assert.Single(discovered);
        Assert.Single(finder.Devices);
    }

    [Fact]
    public void Reconcile_DuplicateDevicesWithinSinglePass_RaisesDiscoveredOnce()
    {
        using var finder = NewFinder(new StubDeviceFinder());
        var discovered = new List<IDeviceInfo>();
        finder.DeviceDiscovered += (_, e) => discovered.Add(e.DeviceInfo);

        finder.Reconcile(new[]
        {
            Wifi("AA:BB:CC:DD:EE:01"),
            Wifi("AA:BB:CC:DD:EE:01")
        });

        Assert.Single(discovered);
        Assert.Single(finder.Devices);
    }

    [Fact]
    public void Reconcile_RefreshesMetadataForExistingDevice_WithoutRediscovering()
    {
        // A metadata-only change is not an arrival and not a departure: Discovered stays silent
        // (the device is already known), so does Lost (it is still there) and so does ScanError.
        // It raises DeviceUpdated instead (#725), and the live set carries the newer instance.
        using var finder = NewFinder(new StubDeviceFinder());
        var discovered = new List<IDeviceInfo>();
        var updated = new List<DeviceUpdatedEventArgs>();
        var lost = new List<IDeviceInfo>();
        var errors = new List<Exception>();
        finder.DeviceDiscovered += (_, e) => discovered.Add(e.DeviceInfo);
        finder.DeviceUpdated += (_, e) => updated.Add(e);
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);
        finder.ScanError += (_, e) => errors.Add(e.Error);

        var first = Wifi("AA:BB:CC:DD:EE:01", ip: IPAddress.Parse("192.168.1.10"));
        var renumbered = Wifi("AA:BB:CC:DD:EE:01", ip: IPAddress.Parse("192.168.1.20"));

        finder.Reconcile(new[] { first });
        finder.Reconcile(new[] { renumbered });

        Assert.Single(discovered);
        Assert.Empty(lost);
        Assert.Empty(errors);
        var update = Assert.Single(updated);
        Assert.Same(first, update.PreviousDeviceInfo);
        Assert.Same(renumbered, update.DeviceInfo);
        Assert.Single(finder.Devices);
        Assert.Same(renumbered, finder.Devices[0]);
        Assert.Equal(IPAddress.Parse("192.168.1.20"), finder.Devices[0].IpAddress);
    }

    [Fact]
    public void Reconcile_APassThatRepeatsTheSameDeviceUnchanged_RaisesNothingAtAll()
    {
        // The quiet pass. A device that is simply still there produces no event — including no
        // DeviceUpdated, because nothing about it changed. That is what keeps the new event
        // usable as a redraw trigger: it fires on a change, not on every sighting.
        var device = Wifi("AA:BB:CC:DD:EE:01", ip: IPAddress.Parse("192.168.1.10"));
        using var finder = NewFinder(new StubDeviceFinder());
        var discovered = new List<IDeviceInfo>();
        var updated = new List<DeviceUpdatedEventArgs>();
        var lost = new List<IDeviceInfo>();
        var errors = new List<Exception>();
        finder.DeviceDiscovered += (_, e) => discovered.Add(e.DeviceInfo);
        finder.DeviceUpdated += (_, e) => updated.Add(e);
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);
        finder.ScanError += (_, e) => errors.Add(e.Error);

        finder.Reconcile(new[] { device });
        discovered.Clear();

        finder.Reconcile(new[] { device });
        finder.Reconcile(new[] { device });

        Assert.Empty(discovered);
        Assert.Empty(updated);
        Assert.Empty(lost);
        Assert.Empty(errors);
        Assert.Single(finder.Devices);
    }

    #endregion

    #region Reconcile: metadata updates (issue #725)

    private static DeviceInfo SerialRunning(string sn, string firmware, string port = "COM3")
        => new()
        {
            ConnectionType = ConnectionType.Serial,
            SerialNumber = sn,
            PortName = port,
            Name = "serial",
            FirmwareVersion = firmware
        };

    [Fact]
    public void Reconcile_SerialDeviceRepluggedOntoANewPort_RaisesUpdatedAndKeepsOneRow()
    {
        // The first case from issue #725. The default identity is serial-number-first on
        // purpose, so a replug onto a different COM port is the SAME device: it is neither lost
        // nor rediscovered, and a consumer's row would go on advertising COM3 forever. The
        // update says which device moved and where to.
        using var finder = NewFinder(new StubDeviceFinder());
        var discovered = new List<IDeviceInfo>();
        var updated = new List<DeviceUpdatedEventArgs>();
        var lost = new List<IDeviceInfo>();
        finder.DeviceDiscovered += (_, e) => discovered.Add(e.DeviceInfo);
        finder.DeviceUpdated += (_, e) => updated.Add(e);
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        finder.Reconcile(new[] { Serial("SN-1", port: "COM3") });
        finder.Reconcile(new[] { Serial("SN-1", port: "COM7") });

        var update = Assert.Single(updated);
        Assert.Equal("COM3", update.PreviousDeviceInfo.PortName);
        Assert.Equal("COM7", update.DeviceInfo.PortName);
        Assert.Equal("SN-1", update.DeviceInfo.SerialNumber);

        // The default identity still does its job: one row, not a loss and a rediscovery.
        Assert.Single(discovered);
        Assert.Empty(lost);
        Assert.Single(finder.Devices);
        Assert.Equal("COM7", finder.Devices[0].PortName);
    }

    [Fact]
    public void Reconcile_FirmwareVersionChangesOnAStablePort_RaisesUpdated()
    {
        // The second case from issue #725, and the one no identity selector can work around: the
        // device never moved, so keying the live set by port name would not turn this into a
        // loss and a rediscovery either. Only an update event reports it.
        using var finder = NewFinder(new StubDeviceFinder());
        var updated = new List<DeviceUpdatedEventArgs>();
        var lost = new List<IDeviceInfo>();
        finder.DeviceUpdated += (_, e) => updated.Add(e);
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        finder.Reconcile(new[] { SerialRunning("SN-1", "3.7.2") });
        finder.Reconcile(new[] { SerialRunning("SN-1", "3.8.0") });

        var update = Assert.Single(updated);
        Assert.Equal("3.7.2", update.PreviousDeviceInfo.FirmwareVersion);
        Assert.Equal("3.8.0", update.DeviceInfo.FirmwareVersion);
        Assert.Equal("COM3", update.DeviceInfo.PortName);
        Assert.Empty(lost);
        Assert.Equal("3.8.0", finder.Devices[0].FirmwareVersion);
    }

    [Fact]
    public void Reconcile_DeviceRenamedOnAStablePort_RaisesUpdated()
    {
        // Issue #1092. Over USB, Name is the part number, so a rename changes FriendlyName only.
        // The update event must still report it, or a consumer's row keeps the old name.
        using var finder = NewFinder(new StubDeviceFinder());
        var updated = new List<DeviceUpdatedEventArgs>();
        finder.DeviceUpdated += (_, e) => updated.Add(e);

        finder.Reconcile(new[] { SerialRunning("SN-1", "3.8.0") with { FriendlyName = "Nyquist 1" } });
        finder.Reconcile(new[] { SerialRunning("SN-1", "3.8.0") with { FriendlyName = "Bench rig" } });

        var update = Assert.Single(updated);
        Assert.Equal("Nyquist 1", update.PreviousDeviceInfo.FriendlyName);
        Assert.Equal("Bench rig", update.DeviceInfo.FriendlyName);
        Assert.Equal("Bench rig", finder.Devices[0].FriendlyName);
    }

    [Fact]
    public void Reconcile_BoardAnswersOnlyItsIdentityWhileItRecords_KeepsWhatItReportedBefore()
    {
        // A board that streams or records refuses the status request and answers *IDN? alone
        // (issue #1232). What that reply leaves out is not known to have changed.
        using var finder = NewFinder(new StubDeviceFinder());
        var updated = new List<DeviceUpdatedEventArgs>();
        finder.DeviceUpdated += (_, e) => updated.Add(e);

        finder.Reconcile(new[] { SerialReply(firmware: "3.10.0", friendlyName: "Bench rig", hostName: "NYQ1") });
        finder.Reconcile(new[] { SerialReply() });

        var device = Assert.Single(finder.Devices);
        Assert.Equal("3.10.0", device.FirmwareVersion);
        Assert.Equal("Bench rig", device.FriendlyName);
        Assert.Equal("NYQ1", device.HostName);
        Assert.Empty(updated);

        // A whole answer counts as it is, also for a name that is gone.
        finder.Reconcile(new[] { SerialReply(firmware: "3.11.0") });

        device = Assert.Single(finder.Devices);
        Assert.Equal("3.11.0", device.FirmwareVersion);
        Assert.Null(device.FriendlyName);
        Assert.Single(updated);
    }

    [Fact]
    public void Reconcile_AnotherBusyBoardUnderTheSameIdentity_DoesNotGetTheFirstOnesDetails()
    {
        using var finder = NewFinder(new StubDeviceFinder(), identitySelector: d => d.PortName!);

        finder.Reconcile(new[] { SerialReply(firmware: "3.10.0", friendlyName: "Bench rig") });
        finder.Reconcile(new[] { SerialReply(serialNumber: 43) });

        var device = Assert.Single(finder.Devices);
        Assert.Equal("43", device.SerialNumber);
        Assert.Equal(string.Empty, device.FirmwareVersion);
        Assert.Null(device.FriendlyName);
    }

    private static DeviceInfo SerialReply(
        ulong serialNumber = 42, string firmware = "", string friendlyName = "", string hostName = "")
        => SerialDeviceFinder.BuildDeviceInfo(
            new DaqifiOutMessage
            {
                DevicePn = "Nq1",
                DeviceSn = serialNumber,
                DeviceFwRev = firmware,
                FriendlyDeviceName = friendlyName,
                HostName = hostName
            },
            "COM3",
            locationKey: null);

    [Fact]
    public void Reconcile_SeveralDevicesChangeInOnePass_RaisesUpdatedForEachOne()
    {
        // One event per changed device, and nothing for the device that did not change.
        using var finder = NewFinder(new StubDeviceFinder());
        var updated = new List<DeviceUpdatedEventArgs>();

        var unchanged = Serial("SN-3", port: "COM9");
        finder.Reconcile(new IDeviceInfo[]
        {
            Serial("SN-1", port: "COM1"),
            Serial("SN-2", port: "COM2"),
            unchanged
        });

        finder.DeviceUpdated += (_, e) => updated.Add(e);

        finder.Reconcile(new IDeviceInfo[]
        {
            Serial("SN-1", port: "COM4"),
            Serial("SN-2", port: "COM5"),
            unchanged
        });

        Assert.Equal(2, updated.Count);
        Assert.Contains(updated, u => u.DeviceInfo.SerialNumber == "SN-1" && u.DeviceInfo.PortName == "COM4");
        Assert.Contains(updated, u => u.DeviceInfo.SerialNumber == "SN-2" && u.DeviceInfo.PortName == "COM5");
        Assert.DoesNotContain(updated, u => u.DeviceInfo.SerialNumber == "SN-3");
    }

    [Fact]
    public void Reconcile_RaisesUpdatedAfterDiscoveredAndBeforeLost()
    {
        // Arrivals, then changes, then departures. A consumer applying the events in order is
        // never told about a change to a device it has not been told about yet.
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 1);
        var order = new List<string>();

        finder.Reconcile(new IDeviceInfo[] { Serial("SN-1", port: "COM1"), Serial("SN-2", port: "COM2") });

        finder.DeviceDiscovered += (_, e) => order.Add("discovered:" + e.DeviceInfo.SerialNumber);
        finder.DeviceUpdated += (_, e) => order.Add("updated:" + e.DeviceInfo.SerialNumber);
        finder.DeviceLost += (_, e) => order.Add("lost:" + e.DeviceInfo.SerialNumber);

        // SN-1 moved, SN-2 went away, SN-3 arrived — all in the same pass.
        finder.Reconcile(new IDeviceInfo[] { Serial("SN-1", port: "COM4"), Serial("SN-3", port: "COM3") });

        Assert.Equal(["discovered:SN-3", "updated:SN-1", "lost:SN-2"], order);
    }

    [Fact]
    public void Reconcile_ThrowingUpdatedHandler_DoesNotSuppressOtherDevicesOrThrow()
    {
        // Same discipline as the DeviceDiscovered guard above: a faulty subscriber neither kills
        // reconciliation nor suppresses the notifications for the other devices in the pass, and
        // the fault is surfaced via ScanError.
        using var finder = NewFinder(new StubDeviceFinder());
        var errors = new List<Exception>();
        var updated = new List<IDeviceInfo>();

        finder.Reconcile(new IDeviceInfo[] { Serial("BAD", port: "COM1"), Serial("GOOD", port: "COM2") });

        finder.ScanError += (_, e) => errors.Add(e.Error);
        finder.DeviceUpdated += (_, e) =>
        {
            if (e.DeviceInfo.SerialNumber == "BAD")
            {
                throw new InvalidOperationException("handler boom");
            }

            updated.Add(e.DeviceInfo);
        };

        // "BAD" is processed first, so without per-callback guarding its throw would
        // suppress "GOOD".
        finder.Reconcile(new IDeviceInfo[] { Serial("BAD", port: "COM7"), Serial("GOOD", port: "COM8") });

        Assert.Contains(updated, d => d.SerialNumber == "GOOD");
        Assert.Single(errors);

        // Both refreshes landed in the live set regardless of the handler fault.
        Assert.Equal(2, finder.Devices.Count);
        Assert.All(finder.Devices, d => Assert.Contains(d.PortName, new[] { "COM7", "COM8" }));
    }

    [Fact]
    public void Reconcile_OnlyTheLocalInterfaceChanged_RaisesNothing()
    {
        // LocalInterfaceAddress says which of the host's NICs heard the device, not anything
        // about the device. WifiDeviceFinder broadcasts on every interface at once and keeps
        // whichever reply arrives first, so on a multi-homed host it flips between passes while
        // the device sits still. Comparing it would fire DeviceUpdated on every pass and make
        // the event worthless as a redraw trigger, which is the opposite of what #725 wants.
        using var finder = NewFinder(new StubDeviceFinder());
        var updated = new List<DeviceUpdatedEventArgs>();
        var lost = new List<IDeviceInfo>();
        finder.DeviceUpdated += (_, e) => updated.Add(e);
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        var ip = IPAddress.Parse("192.168.1.50");
        var viaWifi = Wifi("AA:BB", ip: ip) with { LocalInterfaceAddress = IPAddress.Parse("192.168.1.10") };
        var viaEthernet = Wifi("AA:BB", ip: ip) with { LocalInterfaceAddress = IPAddress.Parse("192.168.1.11") };

        finder.Reconcile(new IDeviceInfo[] { viaWifi });
        var changes = finder.Reconcile(new IDeviceInfo[] { viaEthernet });

        Assert.Empty(updated);
        Assert.Empty(lost);
        Assert.Equal(0, changes.MetadataUpdates);

        // The live set still carries the newest pass's value, so a consumer that actually needs
        // the binding hint reads it from Devices rather than from an event.
        Assert.Equal(IPAddress.Parse("192.168.1.11"), finder.Devices[0].LocalInterfaceAddress);
    }

    [Fact]
    public void Reconcile_TheIpChangedAlongsideTheLocalInterface_StillRaisesUpdated()
    {
        // The guard above must not swallow a real change that happens to arrive on a different
        // NIC: the device's own IP moving is exactly what a consumer has to redraw for.
        using var finder = NewFinder(new StubDeviceFinder());
        var updated = new List<DeviceUpdatedEventArgs>();
        finder.DeviceUpdated += (_, e) => updated.Add(e);

        var before = Wifi("AA:BB", ip: IPAddress.Parse("192.168.1.50")) with { LocalInterfaceAddress = IPAddress.Parse("192.168.1.10") };
        var after = Wifi("AA:BB", ip: IPAddress.Parse("192.168.1.51")) with { LocalInterfaceAddress = IPAddress.Parse("192.168.1.11") };

        finder.Reconcile(new IDeviceInfo[] { before });
        finder.Reconcile(new IDeviceInfo[] { after });

        var update = Assert.Single(updated);
        Assert.Equal(IPAddress.Parse("192.168.1.50"), update.PreviousDeviceInfo.IpAddress);
        Assert.Equal(IPAddress.Parse("192.168.1.51"), update.DeviceInfo.IpAddress);
    }

    #endregion

    #region Reconcile: stale removal

    [Fact]
    public void Reconcile_DeviceAbsent_NotLostUntilMissThresholdReached()
    {
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 2);
        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        finder.Reconcile(new[] { Wifi("AA:BB:CC:DD:EE:01") });
        finder.Reconcile(Array.Empty<IDeviceInfo>()); // first miss — still tolerated

        Assert.Empty(lost);
        Assert.Single(finder.Devices);
    }

    [Fact]
    public void Reconcile_DeviceAbsentForThresholdPasses_RaisesLostAndRemoves()
    {
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 2);
        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        var device = Wifi("AA:BB:CC:DD:EE:01");
        finder.Reconcile(new[] { device });
        finder.Reconcile(Array.Empty<IDeviceInfo>()); // miss 1
        finder.Reconcile(Array.Empty<IDeviceInfo>()); // miss 2 -> lost

        Assert.Single(lost);
        Assert.Same(device, lost[0]);
        Assert.Empty(finder.Devices);
    }

    [Fact]
    public void Reconcile_MissThresholdOne_LostAfterSingleAbsence()
    {
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 1);
        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        finder.Reconcile(new[] { Wifi("AA:BB:CC:DD:EE:01") });
        finder.Reconcile(Array.Empty<IDeviceInfo>());

        Assert.Single(lost);
        Assert.Empty(finder.Devices);
    }

    [Fact]
    public void Reconcile_DeviceReappearsBeforeThreshold_ResetsMissCounter()
    {
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 2);
        var lost = new List<IDeviceInfo>();
        var discovered = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);
        finder.DeviceDiscovered += (_, e) => discovered.Add(e.DeviceInfo);

        finder.Reconcile(new[] { Wifi("AA:BB:CC:DD:EE:01") });
        finder.Reconcile(Array.Empty<IDeviceInfo>());          // miss 1
        finder.Reconcile(new[] { Wifi("AA:BB:CC:DD:EE:01") }); // reappears -> reset
        finder.Reconcile(Array.Empty<IDeviceInfo>());          // miss 1 again, not lost

        Assert.Empty(lost);
        Assert.Single(discovered); // reappearance did not re-raise discovered
        Assert.Single(finder.Devices);
    }

    [Fact]
    public void Reconcile_DeviceLostThenReappears_RaisesDiscoveredAgain()
    {
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 1);
        var discovered = new List<IDeviceInfo>();
        finder.DeviceDiscovered += (_, e) => discovered.Add(e.DeviceInfo);

        finder.Reconcile(new[] { Wifi("AA:BB:CC:DD:EE:01") }); // discovered
        finder.Reconcile(Array.Empty<IDeviceInfo>());          // lost
        finder.Reconcile(new[] { Wifi("AA:BB:CC:DD:EE:01") }); // rediscovered

        Assert.Equal(2, discovered.Count);
    }

    [Fact]
    public void Reconcile_PartialResults_KeepsTheDevicesThePassDidNotSee()
    {
        // A pass that runs out of time can answer with only the part of the system it reached.
        // SerialDeviceFinder does exactly that: it catches the pass cancellation and returns the
        // port probes that had already finished. Absence from that list is not evidence that a
        // device went away, so it must not count as a miss. With MissThreshold 1 the old
        // behaviour removed a device that was still plugged in on the very first partial pass.
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 1);
        var lost = new List<IDeviceInfo>();
        var discovered = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);
        finder.DeviceDiscovered += (_, e) => discovered.Add(e.DeviceInfo);

        var reached = Serial("SN-1", port: "COM3");
        var notReached = Serial("SN-2", port: "COM7");
        finder.Reconcile(new[] { (IDeviceInfo)reached, notReached });

        // The partial pass reached COM3 and a device on COM9 that is new, and never got to COM7.
        var arrived = Serial("SN-3", port: "COM9");
        var changes = finder.Reconcile(
            new[] { (IDeviceInfo)reached, arrived },
            busyPorts: null,
            resultsMayBePartial: true);

        Assert.Empty(lost);
        Assert.Equal(0, changes.LostDevices);
        Assert.Contains(finder.Devices, d => ReferenceEquals(d, notReached));

        // What the pass did find is still taken at face value: seeing a device is positive
        // evidence whether or not the pass finished.
        Assert.Equal(2, changes.DevicesSeen);
        Assert.Equal(1, changes.NewDevices);
        Assert.Contains(discovered, d => ReferenceEquals(d, arrived));
        Assert.Equal(3, finder.Devices.Count);
    }

    [Fact]
    public void Reconcile_PartialResultsThenACompletePass_StillLosesADeviceThatIsGone()
    {
        // The partial pass holds a device; it does not make it immortal. The next pass that
        // actually finishes decides, and a device absent from THAT list is lost as before.
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 1);
        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        var device = Serial("SN-1", port: "COM3");
        finder.Reconcile(new[] { (IDeviceInfo)device });
        finder.Reconcile(Array.Empty<IDeviceInfo>(), busyPorts: null, resultsMayBePartial: true);

        Assert.Empty(lost);

        var changes = finder.Reconcile(Array.Empty<IDeviceInfo>());

        Assert.Single(lost);
        Assert.Same(device, lost[0]);
        Assert.Equal(1, changes.LostDevices);
        Assert.Empty(finder.Devices);
    }

    [Fact]
    public void Reconcile_PartialResults_DoesNotResetTheMissCountItSkipped()
    {
        // A partial pass neither counts a miss nor forgives the misses already counted. With
        // MissThreshold 2, one real miss followed by a partial pass followed by one real miss is
        // still two counted misses, so the device is lost on the second one.
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 2);
        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        finder.Reconcile(new[] { (IDeviceInfo)Serial("SN-1", port: "COM3") });
        finder.Reconcile(Array.Empty<IDeviceInfo>());                                     // miss 1
        finder.Reconcile(Array.Empty<IDeviceInfo>(), null, resultsMayBePartial: true);    // not a miss
        Assert.Empty(lost);

        finder.Reconcile(Array.Empty<IDeviceInfo>());                                     // miss 2 -> lost

        Assert.Single(lost);
        Assert.Empty(finder.Devices);
    }

    #endregion

    #region Reconcile: identity

    [Fact]
    public void DefaultIdentity_SameSerialDifferentTransport_AreDistinct()
    {
        using var finder = NewFinder(new StubDeviceFinder());
        var discovered = new List<IDeviceInfo>();
        finder.DeviceDiscovered += (_, e) => discovered.Add(e.DeviceInfo);

        // Same serial number, but one on WiFi (MAC-keyed) and one on Serial (port-keyed):
        // these are two distinct connection options the UI should show separately.
        finder.Reconcile(new IDeviceInfo[]
        {
            Wifi("AA:BB:CC:DD:EE:01", sn: "SHARED"),
            Serial("SHARED")
        });

        Assert.Equal(2, discovered.Count);
        Assert.Equal(2, finder.Devices.Count);
    }

    [Fact]
    public void DefaultIdentity_FallsBackThroughDiscriminators()
    {
        // MAC wins over everything; serial-only device keys on serial; name is the last resort.
        var wifi = Wifi("AA:BB:CC:DD:EE:01", sn: "SN1");
        Assert.StartsWith("Wifi|mac:", ContinuousDeviceFinder.DefaultIdentity(wifi));

        var hid = new DeviceInfo { ConnectionType = ConnectionType.Hid, DevicePath = "path-1", SerialNumber = "SN2" };
        Assert.Equal("Hid|path:path-1", ContinuousDeviceFinder.DefaultIdentity(hid));

        var serial = Serial("SN3", port: "COM7");
        Assert.Equal("Serial|sn:SN3", ContinuousDeviceFinder.DefaultIdentity(serial));

        var nameOnly = new DeviceInfo { ConnectionType = ConnectionType.Unknown, Name = "Bare" };
        Assert.Equal("Unknown|name:Bare", ContinuousDeviceFinder.DefaultIdentity(nameOnly));
    }

    [Fact]
    public void Reconcile_ThrowingDiscoveredHandler_DoesNotSuppressOtherDevicesOrThrow()
    {
        // A faulty subscriber must neither kill reconciliation nor suppress notifications
        // for the other devices in the same pass; the fault is surfaced via ScanError.
        using var finder = NewFinder(new StubDeviceFinder());
        var errors = new List<Exception>();
        var discovered = new List<IDeviceInfo>();
        finder.ScanError += (_, e) => errors.Add(e.Error);
        finder.DeviceDiscovered += (_, e) =>
        {
            if (e.DeviceInfo.SerialNumber == "BAD")
            {
                throw new InvalidOperationException("handler boom");
            }

            discovered.Add(e.DeviceInfo);
        };

        // "BAD" is processed first, so without per-callback guarding its throw would
        // suppress "GOOD".
        finder.Reconcile(new IDeviceInfo[]
        {
            Serial("BAD", port: "COM1"),
            Serial("GOOD", port: "COM2")
        });

        Assert.Contains(discovered, d => d.SerialNumber == "GOOD");
        Assert.Single(errors);
        Assert.Equal(2, finder.Devices.Count); // both tracked regardless of the handler fault
    }

    [Fact]
    public void Reconcile_ThrowingHandler_DoesNotStarveTheHandlersAfterIt()
    {
        using var finder = NewFinder(new StubDeviceFinder(), missThreshold: 1);
        var raised = new List<string>();
        var errors = new List<string>();
        finder.DeviceDiscovered += (_, _) => throw new InvalidOperationException("discovered boom");
        finder.DeviceDiscovered += (_, _) => raised.Add("discovered");
        finder.DeviceUpdated += (_, _) => throw new InvalidOperationException("updated boom");
        finder.DeviceUpdated += (_, _) => raised.Add("updated");
        finder.DeviceLost += (_, _) => throw new InvalidOperationException("lost boom");
        finder.DeviceLost += (_, _) => raised.Add("lost");
        finder.ScanError += (_, _) => throw new InvalidOperationException("a faulty ScanError handler");
        finder.ScanError += (_, e) => errors.Add(e.Error.Message);

        finder.Reconcile(new IDeviceInfo[] { Serial("SN-1", port: "COM1") });
        finder.Reconcile(new IDeviceInfo[] { Serial("SN-1", port: "COM7") });
        finder.Reconcile(Array.Empty<IDeviceInfo>());

        Assert.Equal(["discovered", "updated", "lost"], raised);

        // Each faulty handler is reported once, and the faulty ScanError handler is not reported.
        Assert.Equal(["discovered boom", "updated boom", "lost boom"], errors);
    }

    [Fact]
    public void Reconcile_CustomIdentitySelector_GroupsByCustomKey()
    {
        // Collapse everything to a single key so two physically-distinct devices are
        // treated as one — proves the selector is honored.
        using var finder = NewFinder(new StubDeviceFinder(), identitySelector: _ => "constant");
        var discovered = new List<IDeviceInfo>();
        finder.DeviceDiscovered += (_, e) => discovered.Add(e.DeviceInfo);

        finder.Reconcile(new IDeviceInfo[]
        {
            Wifi("AA:BB:CC:DD:EE:01"),
            Wifi("AA:BB:CC:DD:EE:02")
        });

        Assert.Single(discovered);
        Assert.Single(finder.Devices);
    }

    [Fact]
    public void Reconcile_NullIdentitySelectorResult_FallsBackToDefaultIdentity()
    {
        // A selector returning null must not collapse distinct devices onto one empty key;
        // GetIdentity falls back to the default per-transport identity instead.
        using var finder = NewFinder(new StubDeviceFinder(), identitySelector: _ => null!);
        var discovered = new List<IDeviceInfo>();
        finder.DeviceDiscovered += (_, e) => discovered.Add(e.DeviceInfo);

        finder.Reconcile(new IDeviceInfo[]
        {
            Wifi("AA:BB:CC:DD:EE:01"),
            Wifi("AA:BB:CC:DD:EE:02")
        });

        Assert.Equal(2, discovered.Count);
        Assert.Equal(2, finder.Devices.Count);
    }

    #endregion

    #region Lifecycle

    [Fact]
    public async Task Start_WhenAlreadyRunning_Throws()
    {
        using var finder = NewFinder(new StubDeviceFinder());
        finder.Start();
        try
        {
            Assert.Throws<InvalidOperationException>(() => finder.Start());
        }
        finally
        {
            await finder.StopAsync();
        }
    }

    [Fact]
    public async Task StopAsync_WhenNotRunning_DoesNotThrow()
    {
        using var finder = NewFinder(new StubDeviceFinder());
        await finder.StopAsync();
        Assert.False(finder.IsRunning);
    }

    [Fact]
    public void Dispose_LeavesInnerFinderOpen_WhenConfigured()
    {
        var inner = new StubDeviceFinder();
        var finder = NewFinder(inner, leaveInnerFinderOpen: true);

        finder.Dispose();

        Assert.False(inner.Disposed);
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var inner = new StubDeviceFinder();
        var finder = NewFinder(inner, leaveInnerFinderOpen: false);

        // The first dispose disposes the inner finder and leaves the finder unusable.
        finder.Dispose();
        Assert.Equal(1, inner.DisposeCount);
        Assert.Throws<ObjectDisposedException>(() => finder.Start());

        // The second dispose returns early: the inner finder is not disposed a second time, and
        // the finder stays disposed, so Start still throws (DeviceFinderBaseTests' post-dispose
        // contract).
        finder.Dispose();
        Assert.Equal(1, inner.DisposeCount);
        Assert.Throws<ObjectDisposedException>(() => finder.Start());
    }

    #endregion

    #region Scan loop integration

    [Fact]
    public async Task Start_DiscoversDevice_RaisesDeviceDiscoveredAndPopulatesDevices()
    {
        var device = Wifi("AA:BB:CC:DD:EE:01");
        var inner = new ScriptedDeviceFinder(new[] { (IReadOnlyList<IDeviceInfo>)new[] { device } });
        // Every pass after the first is empty, so with the default threshold a loaded runner can
        // fit two 10 ms passes between the signal and StopAsync and legitimately drop the device.
        // A huge threshold keeps it in Devices for the life of the test.
        using var finder = NewFinder(inner, missThreshold: 1_000_000);

        var discoveredSignal = new TaskCompletionSource<IDeviceInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        finder.DeviceDiscovered += (_, e) => discoveredSignal.TrySetResult(e.DeviceInfo);

        finder.Start();
        var discovered = await AwaitSignal(discoveredSignal);
        await finder.StopAsync();

        Assert.Same(device, discovered);
        Assert.Contains(finder.Devices, d => ReferenceEquals(d, device));
    }

    [Fact]
    public async Task Start_DeviceDisappears_RaisesDeviceLost()
    {
        var device = Wifi("AA:BB:CC:DD:EE:01");
        // One pass sees the device; every later pass returns nothing.
        var inner = new ScriptedDeviceFinder(new[] { (IReadOnlyList<IDeviceInfo>)new[] { device } });
        using var finder = NewFinder(inner, missThreshold: 1);

        var lostSignal = new TaskCompletionSource<IDeviceInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        finder.DeviceLost += (_, e) => lostSignal.TrySetResult(e.DeviceInfo);

        finder.Start();
        var lost = await AwaitSignal(lostSignal);
        await finder.StopAsync();

        Assert.Same(device, lost);
        Assert.DoesNotContain(finder.Devices, d => ReferenceEquals(d, device));
    }

    [Fact]
    public async Task Start_PassThrows_RaisesScanErrorAndKeepsRunning()
    {
        var inner = new ScriptedDeviceFinder(Array.Empty<IReadOnlyList<IDeviceInfo>>())
        {
            ThrowOnEveryPass = new InvalidOperationException("boom")
        };
        using var finder = NewFinder(inner);

        var errorSignal = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        finder.ScanError += (_, e) => errorSignal.TrySetResult(e.Error);

        finder.Start();
        var error = await AwaitSignal(errorSignal);

        Assert.IsType<InvalidOperationException>(error);
        Assert.True(finder.IsRunning); // a thrown pass must not kill the loop

        await finder.StopAsync();
    }

    [Fact]
    public async Task Start_ThrowingIdentitySelector_RaisesScanErrorAndKeepsRunning()
    {
        var inner = new ScriptedDeviceFinder(new[] { (IReadOnlyList<IDeviceInfo>)new[] { Wifi("AA:BB:CC:DD:EE:01") } });
        using var finder = NewFinder(inner, identitySelector: _ => throw new InvalidOperationException("selector boom"));

        var errorSignal = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        finder.ScanError += (_, e) => errorSignal.TrySetResult(e.Error);

        finder.Start();
        var error = await AwaitSignal(errorSignal);

        Assert.IsType<InvalidOperationException>(error);
        Assert.True(finder.IsRunning); // a throwing identity selector must not kill the loop

        await finder.StopAsync();
    }

    [Fact]
    public async Task Start_ThrowingUpdatedHandler_RaisesScanErrorAndKeepsRunning()
    {
        // The new event gets the same guarantee as the others: a consumer whose redraw code
        // throws loses its own notification, not the scan loop. The device also keeps moving in
        // the live set, so the fault costs nothing but the handler's own work.
        var inner = new ScriptedPassFinder(
            ScriptedPassFinder.Finds(Serial("SN-1", port: "COM3")),
            ScriptedPassFinder.Finds(Serial("SN-1", port: "COM7")));
        using var finder = NewFinder(inner);

        var errorSignal = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        finder.ScanError += (_, e) => errorSignal.TrySetResult(e.Error);
        finder.DeviceUpdated += (_, _) => throw new InvalidOperationException("redraw boom");

        finder.Start();
        var error = await AwaitSignal(errorSignal);

        Assert.IsType<InvalidOperationException>(error);
        Assert.True(finder.IsRunning); // a throwing DeviceUpdated handler must not kill the loop

        await WaitUntil.ThatAsync(
            () => inner.PassesStarted >= 3,
            () => $"the loop stopped after {inner.PassesStarted} passes",
            WaitTimeout);
        Assert.Equal("COM7", finder.Devices[0].PortName);

        await finder.StopAsync();
    }

    [Fact]
    public async Task Start_WhenEveryLaterPassTimesOut_KeepsTheLiveSetAndRaisesNothing()
    {
        // The degraded pass. The first pass finds the device; every later pass runs out of its
        // own PassTimeout and the finder answers with OperationCanceledException. The loop treats
        // that as a skipped pass: the device is NOT missed (MissThreshold is 1 here, so a single
        // counted miss would lose it), and it is NOT an error either.
        //
        // That is the behaviour issue #725 asks to keep and to make visible: with no event on any
        // channel, a consumer watching this finder sees exactly what it sees during a healthy
        // quiet pass, even though discovery has stopped working.
        var device = Wifi("AA:BB:CC:DD:EE:01");
        var inner = new TimingOutDeviceFinder(new[] { (IDeviceInfo)device });
        using var finder = new ContinuousDeviceFinder(inner, new ContinuousDiscoveryOptions
        {
            MissThreshold = 1,
            Interval = TimeSpan.FromMilliseconds(10),
            PassTimeout = TimeSpan.FromMilliseconds(50)
        });

        var discovered = new List<IDeviceInfo>();
        var lost = new List<IDeviceInfo>();
        var errors = new List<Exception>();
        finder.DeviceDiscovered += (_, e) => discovered.Add(e.DeviceInfo);
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);
        finder.ScanError += (_, e) => errors.Add(e.Error);

        finder.Start();
        await WaitUntil.ThatAsync(
            () => inner.PassesStarted >= 4,
            () => $"the finder only started {inner.PassesStarted} passes; three timed-out passes were needed",
            WaitTimeout);
        await finder.StopAsync();

        Assert.Single(discovered);
        Assert.Empty(lost);
        Assert.Empty(errors);
        Assert.Contains(finder.Devices, d => ReferenceEquals(d, device));
    }

    [Fact]
    public async Task StopAsync_CancelsInFlightPass_WithoutWaitingForPassTimeout()
    {
        // PassTimeout is huge; if the in-flight pass were not cancellable, StopAsync would block
        // for ~30s. With cancellable passes it returns as soon as cancellation propagates.
        var inner = new BlockingDeviceFinder();
        using var finder = new ContinuousDeviceFinder(inner, new ContinuousDiscoveryOptions
        {
            PassTimeout = TimeSpan.FromSeconds(30),
            Interval = TimeSpan.Zero
        });

        finder.Start();
        await WaitUntil.ThatAsync(
            () => inner.PassesStarted > 0,
            "the finder never started a pass",
            WaitTimeout);

        var sw = Stopwatch.StartNew();
        await finder.StopAsync();
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"StopAsync took {sw.Elapsed}; expected prompt cancellation.");
        Assert.False(finder.IsRunning);
    }

    [Fact]
    public async Task Dispose_WithInFlightPass_StopsPromptlyAndDisposesInnerFinder()
    {
        var inner = new BlockingDeviceFinder();
        var finder = new ContinuousDeviceFinder(inner, new ContinuousDiscoveryOptions
        {
            PassTimeout = TimeSpan.FromSeconds(30),
            Interval = TimeSpan.Zero
        });

        finder.Start();
        await WaitUntil.ThatAsync(
            () => inner.PassesStarted > 0,
            "the finder never started a pass",
            WaitTimeout);

        var sw = Stopwatch.StartNew();
        finder.Dispose(); // must cancel the in-flight pass, not wait out the 30s PassTimeout
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"Dispose took {sw.Elapsed}; expected prompt cancellation.");
        Assert.True(inner.Disposed); // inner finder disposed only after the loop stopped
    }

    // The next three tests stop the loop while its pass is stuck inside the wrapped finder (one
    // that does not honour cancellation), so StopAsync is left waiting. Before the Stopping state
    // existed, the finder already read "not running" in that window and had forgotten the loop.

    // How long the tests below watch for something that must not happen. The failure they guard
    // against shows within milliseconds: a second loop calls the finder as soon as it is scheduled.
    private static readonly TimeSpan NoOverlapWindow = TimeSpan.FromMilliseconds(300);

    private static ContinuousDeviceFinder NewStuckPassFinder(GatedDeviceFinder inner)
        => new(inner, new ContinuousDiscoveryOptions
        {
            // Long enough that only the gate, never the pass deadline, ends the stuck pass.
            PassTimeout = TimeSpan.FromSeconds(30),
            Interval = TimeSpan.FromMilliseconds(10)
        });

    [Fact]
    public async Task Start_WhileAStopIsWaitingForThePass_DoesNotRunASecondPassBesideIt()
    {
        var inner = new GatedDeviceFinder();
        using var finder = NewStuckPassFinder(inner);

        finder.Start();
        await WaitUntil.ThatAsync(() => inner.PassesStarted == 1, "the finder never started a pass", WaitTimeout);

        var stop = finder.StopAsync();
        Assert.False(stop.IsCompleted, "the stuck pass should keep StopAsync waiting");

        // Not refused, and not blocking: the restart is queued behind the loop being stopped.
        finder.Start();
        Assert.True(finder.IsRunning);

        WaitUntil.HoldsFor(
            () => inner.PassesStarted == 1,
            "a second loop called the finder while the stopped loop's pass was still inside it",
            NoOverlapWindow);

        inner.ReleaseFirstPass();
        await stop.WaitAsync(WaitTimeout);

        await WaitUntil.ThatAsync(
            () => inner.PassesStarted > 1,
            "the restarted loop never ran a pass once the old loop had exited",
            WaitTimeout);
        Assert.Equal(1, inner.MaxConcurrentPasses);
        Assert.True(finder.IsRunning, "the stop that finished late must not stop the loop started after it");

        await finder.StopAsync();
        Assert.False(finder.IsRunning);
    }

    [Fact]
    public async Task StopAsync_CalledAgainWhileTheFirstIsWaiting_WaitsForTheSameLoop()
    {
        var inner = new GatedDeviceFinder();
        using var finder = NewStuckPassFinder(inner);

        finder.Start();
        await WaitUntil.ThatAsync(() => inner.PassesStarted == 1, "the finder never started a pass", WaitTimeout);

        var firstStop = finder.StopAsync();
        var secondStop = finder.StopAsync();

        // The loop has not stopped, so neither call may claim it has.
        Assert.False(firstStop.IsCompleted);
        Assert.False(secondStop.IsCompleted, "the second StopAsync returned while the loop was still in its pass");

        inner.ReleaseFirstPass();
        await Task.WhenAll(firstStop, secondStop).WaitAsync(WaitTimeout);
        Assert.False(finder.IsRunning);
    }

    [Fact]
    public async Task Dispose_WhileAStopIsWaitingForThePass_DoesNotDisposeTheInnerFinderUnderIt()
    {
        var inner = new GatedDeviceFinder();
        var finder = NewStuckPassFinder(inner);

        finder.Start();
        await WaitUntil.ThatAsync(() => inner.PassesStarted == 1, "the finder never started a pass", WaitTimeout);

        var stop = finder.StopAsync();
        var dispose = Task.Run(finder.Dispose);

        WaitUntil.HoldsFor(
            () => !inner.Disposed,
            "Dispose disposed the inner finder while the stopped loop's pass was still inside it",
            NoOverlapWindow);

        inner.ReleaseFirstPass();
        await Task.WhenAll(stop, dispose).WaitAsync(WaitTimeout);

        Assert.True(inner.Disposed);
        Assert.False(inner.DisposedDuringPass);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispose_WhenThePassOutlastsItsWait_DisposesTheInnerFinderOnlyAfterThePassReturns(bool stopFirst)
    {
        var inner = new GatedDeviceFinder();

        // A short PassTimeout bounds how long Dispose waits; the gated pass ignores it and stays.
        var finder = new ContinuousDeviceFinder(inner, new ContinuousDiscoveryOptions
        {
            PassTimeout = TimeSpan.FromMilliseconds(100),
            Interval = TimeSpan.FromMilliseconds(10)
        });

        finder.Start();
        await WaitUntil.ThatAsync(() => inner.PassesStarted == 1, "the finder never started a pass", WaitTimeout);

        var stop = stopFirst ? finder.StopAsync() : Task.CompletedTask;

        // Returns once its bounded wait runs out, with the pass still inside the finder.
        finder.Dispose();

        Assert.False(inner.Disposed, "Dispose disposed the inner finder while the pass was still inside it");

        inner.ReleaseFirstPass();
        await stop.WaitAsync(WaitTimeout);

        await WaitUntil.ThatAsync(
            () => inner.Disposed,
            "the inner finder was never disposed after the pass returned",
            WaitTimeout);
        Assert.Equal(1, inner.DisposeCount);
        Assert.False(inner.DisposedDuringPass);
    }

    [Fact]
    public async Task StopAsync_CancelledWhileThePassIsStuck_AbandonsTheWaitButNotTheStop()
    {
        var inner = new GatedDeviceFinder();
        using var finder = NewStuckPassFinder(inner);

        finder.Start();
        await WaitUntil.ThatAsync(() => inner.PassesStarted == 1, "the finder never started a pass", WaitTimeout);

        using var cts = new CancellationTokenSource();
        var stop = finder.StopAsync(cts.Token);
        Assert.False(stop.IsCompleted, "the stuck pass should keep StopAsync waiting");

        cts.Cancel();
        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop.WaitAsync(WaitTimeout));
        Assert.Equal(cts.Token, canceled.CancellationToken);

        // The stop itself stands: the loop exits with its pass, and the finder can start again.
        Assert.False(finder.IsRunning);
        var secondStop = finder.StopAsync();
        Assert.False(secondStop.IsCompleted, "the loop is still inside its pass");

        inner.ReleaseFirstPass();
        await secondStop.WaitAsync(WaitTimeout);
        Assert.Equal(1, inner.PassesStarted);

        finder.Start();
        await WaitUntil.ThatAsync(() => inner.PassesStarted > 1, "the finder never ran again", WaitTimeout);
        await finder.StopAsync();
    }

    [Fact]
    public async Task StopAsync_WithACancelledToken_StillStopsTheLoop()
    {
        var inner = new StubDeviceFinder();
        using var finder = NewFinder(inner);
        finder.Start();

        // Whether the loop exits before the token is looked at is a race, so either result is fine.
        await Record.ExceptionAsync(() => finder.StopAsync(new CancellationToken(canceled: true)));

        Assert.False(finder.IsRunning);
        await finder.StopAsync().WaitAsync(WaitTimeout);

        // Nothing left to wait for, so nothing for the token to cancel.
        await finder.StopAsync(new CancellationToken(canceled: true));
    }

    [Fact]
    public async Task DisposeAsync_WithInFlightPass_StopsPromptlyAndDisposesInnerFinder()
    {
        var inner = new BlockingDeviceFinder();
        var finder = new ContinuousDeviceFinder(inner, new ContinuousDiscoveryOptions
        {
            PassTimeout = TimeSpan.FromSeconds(30),
            Interval = TimeSpan.Zero
        });

        finder.Start();
        await WaitUntil.ThatAsync(() => inner.PassesStarted > 0, "the finder never started a pass", WaitTimeout);

        await finder.DisposeAsync().AsTask().WaitAsync(WaitTimeout);

        Assert.True(inner.Disposed); // inner finder disposed only after the loop stopped
        Assert.Throws<ObjectDisposedException>(() => finder.Start());
    }

    [Fact]
    public async Task DisposeAsync_WhileThePassIsStuck_DoesNotBlockTheCaller()
    {
        var inner = new GatedDeviceFinder();
        var finder = NewStuckPassFinder(inner);

        finder.Start();
        await WaitUntil.ThatAsync(() => inner.PassesStarted == 1, "the finder never started a pass", WaitTimeout);

        // Were this to block, it would do so for the 30 s PassTimeout, with the gate still shut.
        var dispose = finder.DisposeAsync().AsTask();
        Assert.False(dispose.IsCompleted);
        Assert.False(inner.Disposed);

        inner.ReleaseFirstPass();
        await dispose.WaitAsync(WaitTimeout);

        Assert.Equal(1, inner.DisposeCount);
        Assert.False(inner.DisposedDuringPass);
    }

    [Fact]
    public async Task DisposeAsync_WhenThePassOutlastsItsWait_DisposesTheInnerFinderOnlyAfterThePassReturns()
    {
        var inner = new GatedDeviceFinder();
        var finder = new ContinuousDeviceFinder(inner, new ContinuousDiscoveryOptions
        {
            PassTimeout = TimeSpan.FromMilliseconds(100),
            Interval = TimeSpan.FromMilliseconds(10)
        });

        finder.Start();
        await WaitUntil.ThatAsync(() => inner.PassesStarted == 1, "the finder never started a pass", WaitTimeout);

        await finder.DisposeAsync().AsTask().WaitAsync(WaitTimeout);
        Assert.False(inner.Disposed, "DisposeAsync disposed the inner finder while the pass was still inside it");

        inner.ReleaseFirstPass();
        await WaitUntil.ThatAsync(
            () => inner.Disposed,
            "the inner finder was never disposed after the pass returned",
            WaitTimeout);
        Assert.False(inner.DisposedDuringPass);
    }

    [Fact]
    public async Task DisposeAsync_IsIdempotent_AndLeavesInnerFinderOpenWhenConfigured()
    {
        var owned = new StubDeviceFinder();
        var finder = NewFinder(owned, leaveInnerFinderOpen: false);
        await finder.DisposeAsync();
        await finder.DisposeAsync();
        finder.Dispose();
        Assert.Equal(1, owned.DisposeCount);

        var shared = new StubDeviceFinder();
        await NewFinder(shared, leaveInnerFinderOpen: true).DisposeAsync();
        Assert.Equal(0, shared.DisposeCount);
    }

    [Fact]
    public async Task Start_HidEnumerationTimesOut_DoesNotLoseTheDevice()
    {
        // HidDeviceFinder answers all at once or not at all, so a pass that times out in it returns
        // an empty list. MissThreshold is 1: reading that list as a census would lose the device.
        var enumerator = new HangingAfterFirstEnumerator(
            new HidDeviceInfo(DaqifiUsbIds.VendorId, DaqifiUsbIds.BootloaderProductId, "/dev/hid0", "SN1"));
        var lost = 0;
        await using var finder = new ContinuousDeviceFinder(
            new HidDeviceFinder(enumerator),
            new ContinuousDiscoveryOptions
            {
                MissThreshold = 1,
                Interval = TimeSpan.FromMilliseconds(10),
                PassTimeout = TimeSpan.FromMilliseconds(50)
            });
        finder.DeviceLost += (_, _) => Interlocked.Increment(ref lost);

        finder.Start();
        await WaitUntil.ThatAsync(
            () => enumerator.Calls >= 4,
            () => $"only {enumerator.Calls} passes started",
            WaitTimeout);
        await finder.StopAsync();

        Assert.Equal(0, lost);
        Assert.Single(finder.Devices);
    }

    private sealed class HangingAfterFirstEnumerator(HidDeviceInfo device) : IHidDeviceEnumerator
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public async Task<IReadOnlyList<HidDeviceInfo>> EnumerateAsync(
            int? vendorId = null, int? productId = null, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) > 1)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return [device];
        }
    }

    #endregion

    #region Pass reports

    // The cadence every report test runs at. Small enough to keep the tests quick, and the
    // interval is what a report carries as NextPassDelay, so it appears in the expected values.
    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan ReportPassTimeout = TimeSpan.FromMilliseconds(50);

    private static ContinuousDeviceFinder NewReportingFinder(
        IDeviceFinder inner,
        IProgress<DiscoveryPassReport>? progress)
        => new(inner, new ContinuousDiscoveryOptions
        {
            // One miss loses a device, so a pass that finds nothing shows up as a loss in the
            // very next report instead of the one after it.
            MissThreshold = 1,
            Interval = ReportInterval,
            PassTimeout = ReportPassTimeout,
            Progress = progress
        });

    private static DiscoveryPassReport Report(
        DiscoveryPassOutcome outcome,
        int devicesSeen = 0,
        int newDevices = 0,
        int metadataUpdates = 0,
        int lostDevices = 0,
        int liveDeviceCount = 0)
        => new()
        {
            Outcome = outcome,
            DevicesSeen = devicesSeen,
            NewDevices = newDevices,
            MetadataUpdates = metadataUpdates,
            LostDevices = lostDevices,
            LiveDeviceCount = liveDeviceCount,
            NextPassDelay = ReportInterval
        };

    [Fact]
    public async Task Start_WithEveryKindOfPassInARow_ReportsThemInOrder()
    {
        // The whole point of issue #725 in one assertion. Six passes, each a different kind, and
        // the sink sees six reports that tell them apart. Without the sink, passes 1, 3 and 4
        // raise nothing at all, so a consumer sees the same thing for a pass that broke, a pass
        // that was quiet, and a pass that changed a device's address.
        var device = Wifi("AA:BB:CC:DD:EE:01", ip: IPAddress.Parse("192.168.1.10"));
        var readdressed = Wifi("AA:BB:CC:DD:EE:01", ip: IPAddress.Parse("192.168.1.20"));
        var progress = new RecordingPassProgress();
        var inner = new ScriptedPassFinder(
            ScriptedPassFinder.TimesOut(),
            ScriptedPassFinder.Finds(device),
            ScriptedPassFinder.Finds(device),
            ScriptedPassFinder.Finds(readdressed),
            ScriptedPassFinder.Finds(),
            ScriptedPassFinder.Throws(new InvalidOperationException("the transport went away")));

        using var finder = NewReportingFinder(inner, progress);
        finder.ScanError += (_, _) => { };

        finder.Start();
        await WaitUntil.ThatAsync(
            () => progress.Count >= 6,
            () => $"only {progress.Count} of the 6 scripted passes were reported",
            WaitTimeout);
        await finder.StopAsync();

        Assert.Equal(
            [
                // 1. The pass ran out of its own PassTimeout. Nothing was reconciled, so every
                //    count is zero — and the live set is empty, which it says rather than guesses.
                Report(DiscoveryPassOutcome.TimedOut),

                // 2. A device arrived. DeviceDiscovered was raised for it before this report.
                Report(DiscoveryPassOutcome.Completed, devicesSeen: 1, newDevices: 1, liveDeviceCount: 1),

                // 3. The quiet pass: the same device, unchanged. No event, and now a report that
                //    says the pass worked and found nothing new.
                Report(DiscoveryPassOutcome.Completed, devicesSeen: 1, liveDeviceCount: 1),

                // 4. The same device on a new IP address. Still no event, because it neither
                //    arrived nor went away, so this count is the only way to learn the row is
                //    out of date.
                Report(DiscoveryPassOutcome.Completed, devicesSeen: 1, metadataUpdates: 1, liveDeviceCount: 1),

                // 5. The device is gone. MissThreshold is 1, so it leaves the live set at once
                //    and DeviceLost was raised before this report.
                Report(DiscoveryPassOutcome.Completed, lostDevices: 1),

                // 6. The pass threw. The exception itself went to ScanError; the report says the
                //    pass produced nothing usable.
                Report(DiscoveryPassOutcome.Failed),
            ],
            progress.Snapshot().Take(6));
    }

    [Fact]
    public async Task Start_WhenEveryLaterPassTimesOut_KeepsReportingTimedOutWithTheDeviceStillLive()
    {
        // The degraded run, which is the case a user actually suffers: discovery stopped working
        // but the device list still looks right. Every report says TimedOut and says one device
        // is still live, so a consumer can mark the list as stale instead of trusting it.
        var device = Wifi("AA:BB:CC:DD:EE:01");
        var progress = new RecordingPassProgress();
        var inner = new TimingOutDeviceFinder(new[] { (IDeviceInfo)device });
        using var finder = NewReportingFinder(inner, progress);

        finder.Start();
        await WaitUntil.ThatAsync(
            () => progress.Count >= 4,
            () => $"only {progress.Count} passes were reported",
            WaitTimeout);
        await finder.StopAsync();

        Assert.Equal(
            [
                Report(DiscoveryPassOutcome.Completed, devicesSeen: 1, newDevices: 1, liveDeviceCount: 1),
                Report(DiscoveryPassOutcome.TimedOut, liveDeviceCount: 1),
                Report(DiscoveryPassOutcome.TimedOut, liveDeviceCount: 1),
                Report(DiscoveryPassOutcome.TimedOut, liveDeviceCount: 1),
            ],
            progress.Snapshot().Take(4));
        Assert.Contains(finder.Devices, d => ReferenceEquals(d, device));
    }

    [Fact]
    public async Task Start_WhenATimedOutPassAnswersWithPartOfTheSystem_KeepsTheRest()
    {
        // The same degraded run, but with the finder that answers a timeout by handing back what
        // it had collected instead of throwing. SerialDeviceFinder is that finder: it catches the
        // pass cancellation and returns the port probes that already finished, and
        // AllTransportsDeviceFinder passes that through. The pass therefore arrives as a SHORT
        // list of real devices, and the device the probe never reached must keep its place.
        //
        // MissThreshold is 1 here, so counting that device as a miss would drop a device that is
        // still plugged in on the first slow pass.
        var reached = Serial("SN-1", port: "COM3");
        var notReached = Serial("SN-2", port: "COM7");
        var progress = new RecordingPassProgress();
        var inner = new ScriptedPassFinder(
            ScriptedPassFinder.Finds(reached, notReached),
            ScriptedPassFinder.TimesOutReturning(reached));

        using var finder = NewReportingFinder(inner, progress);
        var lost = new List<IDeviceInfo>();
        var errors = new List<Exception>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);
        finder.ScanError += (_, e) => errors.Add(e.Error);

        finder.Start();
        await WaitUntil.ThatAsync(
            () => progress.Count >= 3,
            () => $"only {progress.Count} passes were reported",
            WaitTimeout);
        await finder.StopAsync();

        Assert.Empty(lost);
        Assert.Empty(errors);
        Assert.Contains(finder.Devices, d => ReferenceEquals(d, notReached));
        Assert.Equal(2, finder.Devices.Count);

        Assert.Equal(
            [
                Report(DiscoveryPassOutcome.Completed, devicesSeen: 2, newDevices: 2, liveDeviceCount: 2),

                // The pass saw one of the two devices and ran out of time. It is reported as
                // TimedOut with one device seen and nothing lost, and both devices stay live.
                Report(DiscoveryPassOutcome.TimedOut, devicesSeen: 1, liveDeviceCount: 2),
                Report(DiscoveryPassOutcome.TimedOut, devicesSeen: 1, liveDeviceCount: 2),
            ],
            progress.Snapshot().Take(3));
    }

    [Fact]
    public async Task Start_WhenTheFinderAlwaysRunsToTheDeadline_StillLosesADeviceThatWentAway()
    {
        // The regression guard for inferring partialness from the pass deadline. WifiDeviceFinder
        // passes Timeout.InfiniteTimeSpan to its own discovery, so its receive loops run until the
        // caller's token fires and then return a COMPLETE list; MdnsDeviceFinder documents the
        // same ("no natural end"). Under ContinuousDeviceFinder that token IS the pass timeout, so
        // the deadline elapses on every healthy pass.
        //
        // Reading that as "the results may be partial" suppressed miss counting on every pass, and
        // DeviceLost stopped firing entirely for every WiFi and mDNS device: a device powered off
        // or taken off the network stayed in the live set forever.
        var stays = Wifi("AA:BB:CC:DD:EE:01");
        var leaves = Wifi("AA:BB:CC:DD:EE:02");
        var progress = new RecordingPassProgress();
        var inner = new ScriptedPassFinder(
            ScriptedPassFinder.ListensUntilTheDeadline(stays, leaves),
            ScriptedPassFinder.ListensUntilTheDeadline(stays));

        using var finder = NewReportingFinder(inner, progress);
        var lost = new List<IDeviceInfo>();
        var errors = new List<Exception>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);
        finder.ScanError += (_, e) => errors.Add(e.Error);

        finder.Start();
        await WaitUntil.ThatAsync(
            () => progress.Count >= 2,
            () => $"only {progress.Count} passes were reported",
            WaitTimeout);
        await finder.StopAsync();

        Assert.Empty(errors);
        Assert.Contains(lost, d => ReferenceEquals(d, leaves));
        Assert.Equal([stays], finder.Devices);

        Assert.Equal(
            [
                // Both passes used the whole pass budget, and both are Completed: the finder
                // never said its answer was partial, so the answer is a census.
                Report(DiscoveryPassOutcome.Completed, devicesSeen: 2, newDevices: 2, liveDeviceCount: 2),
                Report(DiscoveryPassOutcome.Completed, devicesSeen: 1, lostDevices: 1, liveDeviceCount: 1),
            ],
            progress.Snapshot().Take(2));
    }

    [Fact]
    public async Task Start_WhenTheFinderCannotReportPartialResults_StillLosesADeviceThatWentAway()
    {
        // The same shape through a finder that does not implement IPartialResultReporter at all —
        // a plain IDeviceFinder, which is what a consumer writes and what WifiDeviceFinder was
        // before this seam existed. It also runs to the deadline, so the absence of the seam must
        // read as "complete": treating "the finder cannot tell me" as "assume partial" would
        // disable DeviceLost for every such finder.
        var stays = Wifi("AA:BB:CC:DD:EE:01");
        var leaves = Wifi("AA:BB:CC:DD:EE:02");
        var inner = new DeadlineAnsweringFinder([stays, leaves], [stays]);

        using var finder = new ContinuousDeviceFinder(inner, new ContinuousDiscoveryOptions
        {
            MissThreshold = 1,
            Interval = ReportInterval,
            PassTimeout = ReportPassTimeout
        });

        var lost = new List<IDeviceInfo>();
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);

        finder.Start();
        await WaitUntil.ThatAsync(
            () => lost.Count >= 1,
            () => "the device that went away was never reported lost",
            WaitTimeout);
        await finder.StopAsync();

        Assert.Contains(lost, d => ReferenceEquals(d, leaves));
    }

    [Fact]
    public async Task Start_WhenOnlyMetadataChanged_ReportsTheUpdateAndRaisesDeviceUpdated()
    {
        // The count and the event agree: the pass that changed the port reports one metadata
        // update and raises exactly one DeviceUpdated, and the pass that found the device
        // unchanged reports and raises nothing.
        var device = Serial("SN-1", port: "COM3");
        var moved = Serial("SN-1", port: "COM7");
        var progress = new RecordingPassProgress();
        var inner = new ScriptedPassFinder(
            ScriptedPassFinder.Finds(device),
            ScriptedPassFinder.Finds(moved),
            ScriptedPassFinder.Finds(moved));

        using var finder = NewReportingFinder(inner, progress);
        var discovered = new List<IDeviceInfo>();
        var updated = new List<DeviceUpdatedEventArgs>();
        var lost = new List<IDeviceInfo>();
        var errors = new List<Exception>();
        finder.DeviceDiscovered += (_, e) => discovered.Add(e.DeviceInfo);
        finder.DeviceUpdated += (_, e) => updated.Add(e);
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);
        finder.ScanError += (_, e) => errors.Add(e.Error);

        finder.Start();
        await WaitUntil.ThatAsync(
            () => progress.Count >= 3,
            () => $"only {progress.Count} passes were reported",
            WaitTimeout);
        await finder.StopAsync();

        Assert.Equal(
            [
                Report(DiscoveryPassOutcome.Completed, devicesSeen: 1, newDevices: 1, liveDeviceCount: 1),
                Report(DiscoveryPassOutcome.Completed, devicesSeen: 1, metadataUpdates: 1, liveDeviceCount: 1),
                Report(DiscoveryPassOutcome.Completed, devicesSeen: 1, liveDeviceCount: 1),
            ],
            progress.Snapshot().Take(3));
        Assert.Single(discovered);
        Assert.Empty(lost);
        Assert.Empty(errors);
        var update = Assert.Single(updated);
        Assert.Same(device, update.PreviousDeviceInfo);
        Assert.Same(moved, update.DeviceInfo);
        Assert.Equal("COM7", finder.Devices[0].PortName);
    }

    [Fact]
    public async Task Start_ReportsThePassAfterItsOwnEvents()
    {
        // Order within a pass: the events first, then the summary that explains them. A consumer
        // that redraws on the report therefore sees a live set the report already matches.
        var device = Wifi("AA:BB:CC:DD:EE:01");
        var order = new List<string>();
        var progress = new RecordingPassProgress(_ =>
        {
            lock (order)
            {
                order.Add("report");
            }
        });
        var inner = new ScriptedPassFinder(ScriptedPassFinder.Finds(device));

        using var finder = NewReportingFinder(inner, progress);
        finder.DeviceDiscovered += (_, _) =>
        {
            lock (order)
            {
                order.Add("discovered");
            }
        };

        finder.Start();
        await WaitUntil.ThatAsync(
            () => progress.Count >= 1,
            "the first pass was never reported",
            WaitTimeout);
        await finder.StopAsync();

        lock (order)
        {
            Assert.Equal(["discovered", "report"], order.Take(2));
        }
    }

    [Fact]
    public async Task Start_WithNoProgressSink_BehavesExactlyAsBefore()
    {
        // The seam is optional and additive. A caller that sets nothing gets the default, and the
        // same script produces the same events, the same live set and the same errors as it does
        // with a sink attached.
        Assert.Null(new ContinuousDiscoveryOptions().Progress);

        var device = Wifi("AA:BB:CC:DD:EE:01", ip: IPAddress.Parse("192.168.1.10"));
        var readdressed = Wifi("AA:BB:CC:DD:EE:01", ip: IPAddress.Parse("192.168.1.20"));
        var inner = new ScriptedPassFinder(
            ScriptedPassFinder.TimesOut(),
            ScriptedPassFinder.Finds(device),
            ScriptedPassFinder.Finds(device),
            ScriptedPassFinder.Finds(readdressed),
            ScriptedPassFinder.Finds(),
            ScriptedPassFinder.Throws(new InvalidOperationException("the transport went away")));

        using var finder = NewReportingFinder(inner, progress: null);
        var discovered = new List<IDeviceInfo>();
        var lost = new List<IDeviceInfo>();
        var errors = new List<Exception>();
        finder.DeviceDiscovered += (_, e) => discovered.Add(e.DeviceInfo);
        finder.DeviceLost += (_, e) => lost.Add(e.DeviceInfo);
        finder.ScanError += (_, e) => errors.Add(e.Error);

        finder.Start();
        await WaitUntil.ThatAsync(
            () => inner.PassesStarted >= 6 && errors.Count >= 1,
            () => $"the script was not played out: {inner.PassesStarted} passes, {errors.Count} errors",
            WaitTimeout);
        await finder.StopAsync();

        Assert.Same(device, Assert.Single(discovered));
        Assert.Same(readdressed, Assert.Single(lost));
        Assert.IsType<InvalidOperationException>(errors[0]);
        Assert.Empty(finder.Devices);
        Assert.True(finder.IsRunning == false);
    }

    [Fact]
    public async Task Start_WhenTheProgressHandlerThrows_KeepsTheLoopAndTheDevices()
    {
        // A consumer's status handler must not be able to stop discovery or discard the devices a
        // pass found. The events for them are raised before the report, and the exception goes to
        // ScanError, which is where this class sends every other faulty handler.
        var device = Wifi("AA:BB:CC:DD:EE:01");
        var progress = new RecordingPassProgress(_ => throw new InvalidOperationException("handler blew up"));
        var inner = new ScriptedPassFinder(
            ScriptedPassFinder.Finds(device),
            ScriptedPassFinder.Finds(device),
            ScriptedPassFinder.Finds(device));

        using var finder = NewReportingFinder(inner, progress);
        var discovered = new List<IDeviceInfo>();
        var errors = new List<Exception>();
        finder.DeviceDiscovered += (_, e) => discovered.Add(e.DeviceInfo);
        finder.ScanError += (_, e) => errors.Add(e.Error);

        finder.Start();
        await WaitUntil.ThatAsync(
            () => progress.Count >= 3,
            () => $"the loop stopped after {progress.Count} reports",
            WaitTimeout);

        Assert.True(finder.IsRunning);
        Assert.Same(device, Assert.Single(discovered));
        Assert.Contains(finder.Devices, d => ReferenceEquals(d, device));
        Assert.All(errors, error => Assert.IsType<InvalidOperationException>(error));
        Assert.NotEmpty(errors);

        await finder.StopAsync();
    }

    [Fact]
    public async Task Start_WhenTheProgressHandlerThrowsOperationCanceled_DoesNotStopTheLoop()
    {
        // Cancellation belongs to Stop and Dispose. A handler that throws this exception — by
        // checking a token of its own, say — must not look like one.
        var device = Wifi("AA:BB:CC:DD:EE:01");
        var progress = new RecordingPassProgress(_ => throw new OperationCanceledException("not the loop's token"));
        var inner = new ScriptedPassFinder(
            ScriptedPassFinder.Finds(device),
            ScriptedPassFinder.Finds(device),
            ScriptedPassFinder.Finds(device));

        using var finder = NewReportingFinder(inner, progress);
        finder.ScanError += (_, _) => { };

        finder.Start();
        await WaitUntil.ThatAsync(
            () => progress.Count >= 3,
            () => $"the loop stopped after {progress.Count} reports",
            WaitTimeout);

        Assert.True(finder.IsRunning);
        Assert.Contains(finder.Devices, d => ReferenceEquals(d, device));

        await finder.StopAsync();
    }

    [Fact]
    public async Task Start_WhenTheSinkIsSetAfterConstruction_ReportsNothing()
    {
        // Every value on the options object is read once, at construction. The sink is no
        // different, and the doc comment says so.
        var options = new ContinuousDiscoveryOptions
        {
            MissThreshold = 1,
            Interval = ReportInterval,
            PassTimeout = ReportPassTimeout
        };
        var inner = new ScriptedPassFinder(ScriptedPassFinder.Finds(Wifi("AA:BB:CC:DD:EE:01")));
        using var finder = new ContinuousDeviceFinder(inner, options);

        var progress = new RecordingPassProgress();
        options.Progress = progress;

        finder.Start();
        await WaitUntil.ThatAsync(
            () => inner.PassesStarted >= 3,
            () => $"the finder only started {inner.PassesStarted} passes",
            WaitTimeout);
        await finder.StopAsync();

        Assert.Equal(0, progress.Count);
    }

    #endregion

    #region Scan loop helpers

    private static async Task<T> AwaitSignal<T>(TaskCompletionSource<T> signal)
    {
        var completed = await Task.WhenAny(signal.Task, Task.Delay(WaitTimeout));
        Assert.True(completed == signal.Task, "Timed out waiting for the expected event.");
        return await signal.Task;
    }

    #endregion

    #region DeviceLostEventArgs

    [Fact]
    public void DeviceLostEventArgs_NullDevice_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new DeviceLostEventArgs(null!));
    }

    #endregion

    #region DeviceUpdatedEventArgs

    [Fact]
    public void DeviceUpdatedEventArgs_NullDevice_Throws()
    {
        var device = Serial("SN-1");

        Assert.Throws<ArgumentNullException>(() => new DeviceUpdatedEventArgs(null!, device));
        Assert.Throws<ArgumentNullException>(() => new DeviceUpdatedEventArgs(device, null!));
    }

    #endregion

    #region Fakes

    /// <summary>
    /// Minimal finder used by tests that drive <see cref="ContinuousDeviceFinder.Reconcile"/>
    /// directly or that only need lifecycle behavior. Each pass returns no devices.
    /// </summary>
    private sealed class StubDeviceFinder : IDeviceFinder
    {
        public int DisposeCount { get; private set; }

        public bool Disposed => DisposeCount > 0;

#pragma warning disable CS0067 // Events are part of the interface but unused by this stub.
        public event EventHandler<DeviceDiscoveredEventArgs>? DeviceDiscovered;
        public event EventHandler? DiscoveryCompleted;
#pragma warning restore CS0067

        public Task<IReadOnlyList<IDeviceInfo>> DiscoverAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<IDeviceInfo>>([]);

        public void Dispose() => DisposeCount++;
    }

    /// <summary>
    /// Finder that returns a scripted sequence of pass results. After the script is
    /// exhausted, every subsequent pass returns an empty set (so devices disappear),
    /// which is what the stale-removal loop tests rely on.
    /// </summary>
    private sealed class ScriptedDeviceFinder : IDeviceFinder
    {
        private readonly Queue<IReadOnlyList<IDeviceInfo>> _passes;

        public ScriptedDeviceFinder(IReadOnlyList<IReadOnlyList<IDeviceInfo>> passes)
        {
            _passes = new Queue<IReadOnlyList<IDeviceInfo>>(passes);
        }

        public Exception? ThrowOnEveryPass { get; init; }

#pragma warning disable CS0067 // Events are part of the interface but unused by this fake.
        public event EventHandler<DeviceDiscoveredEventArgs>? DeviceDiscovered;
        public event EventHandler? DiscoveryCompleted;
#pragma warning restore CS0067

        public Task<IReadOnlyList<IDeviceInfo>> DiscoverAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            if (ThrowOnEveryPass != null)
            {
                throw ThrowOnEveryPass;
            }

            IReadOnlyList<IDeviceInfo> next;
            lock (_passes)
            {
                next = _passes.Count > 0 ? _passes.Dequeue() : Array.Empty<IDeviceInfo>();
            }

            return Task.FromResult(next);
        }

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Records every pass report in arrival order, and can throw from the handler afterwards to
    /// stand in for a consumer whose status code is broken.
    /// </summary>
    /// <remarks>
    /// A direct <see cref="IProgress{T}"/> rather than <see cref="Progress{T}"/>: the BCL class
    /// posts to a synchronization context, which would both reorder the assertions and hide a
    /// throwing handler behind its own marshalling. This one reports on the scan loop's own
    /// thread, which is the strict case.
    /// </remarks>
    private sealed class RecordingPassProgress(Action<DiscoveryPassReport>? onReport = null)
        : IProgress<DiscoveryPassReport>
    {
        private readonly List<DiscoveryPassReport> _reports = [];

        public int Count
        {
            get
            {
                lock (_reports)
                {
                    return _reports.Count;
                }
            }
        }

        public IReadOnlyList<DiscoveryPassReport> Snapshot()
        {
            lock (_reports)
            {
                return _reports.ToList();
            }
        }

        public void Report(DiscoveryPassReport value)
        {
            // Recorded before the handler runs, so a throwing handler still shows what it saw.
            lock (_reports)
            {
                _reports.Add(value);
            }

            onReport?.Invoke(value);
        }
    }

    /// <summary>
    /// Finder that plays one scripted behaviour per pass — found these devices, ran out of time,
    /// threw. Pass kinds are written as <see cref="Finds"/>, <see cref="TimesOut"/> and
    /// <see cref="Throws"/>, so a test reads as the sequence of passes it means to produce.
    /// </summary>
    /// <remarks>
    /// Once the script is spent, the last step repeats for as long as the loop runs. Finding
    /// nothing instead would quietly add a pass the test did not ask for — one that loses the
    /// device and raises DeviceLost — in the gap between the test's last assertion and the stop
    /// taking effect, which makes an otherwise deterministic assertion depend on the clock.
    /// </remarks>
    /// <summary>
    /// One scripted pass: what it answers, and whether that answer is a census of the system or
    /// only the part the pass reached. <see cref="ScriptedPassFinder"/> reports the latter through
    /// <c>IPartialResultReporter</c>, which is how a real finder tells
    /// <see cref="ContinuousDeviceFinder"/> that absence from its list proves nothing.
    /// </summary>
    private sealed record PassStep(
        Func<CancellationToken, Task<IReadOnlyList<IDeviceInfo>>> Run,
        bool ResultsArePartial = false);

    private sealed class ScriptedPassFinder : IDeviceFinder, IPartialResultReporter
    {
        private readonly Queue<PassStep> _steps;
        private PassStep? _lastStep;
        private int _passesStarted;
        private int _lastPassWasPartial;

        public ScriptedPassFinder(params PassStep[] steps)
        {
            _steps = new Queue<PassStep>(steps);
        }

        public int PassesStarted => Volatile.Read(ref _passesStarted);

        public bool TakeResultsWerePartialFromLastPass()
            => Interlocked.Exchange(ref _lastPassWasPartial, 0) == 1;

#pragma warning disable CS0067 // Events are part of the interface but unused by this fake.
        public event EventHandler<DeviceDiscoveredEventArgs>? DeviceDiscovered;
        public event EventHandler? DiscoveryCompleted;
#pragma warning restore CS0067

        /// <summary>A pass that answers with exactly these devices.</summary>
        public static PassStep Finds(params IDeviceInfo[] devices)
            => new(_ => Task.FromResult<IReadOnlyList<IDeviceInfo>>(devices));

        /// <summary>
        /// A pass that never answers on its own and throws when its timeout elapses: a finder that
        /// breaks the <see cref="IDeviceFinder"/> contract, which the scan loop tolerates.
        /// </summary>
        public static PassStep TimesOut()
            => new(async token =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return Array.Empty<IDeviceInfo>();
            });

        /// <summary>
        /// A pass that listens until the pass token fires and then answers with everything it
        /// heard — a COMPLETE answer that always uses the whole pass budget. That is what
        /// <c>WifiDeviceFinder</c> and <c>MdnsDeviceFinder</c> do: their
        /// <c>DiscoverAsync</c> has no natural end, so the pass deadline is
        /// what ends it, and the list it returns is still a census. A pass of this shape must be
        /// reported <see cref="DiscoveryPassOutcome.Completed"/> and must still age devices out,
        /// which is why the deadline alone can never stand in for partialness.
        /// </summary>
        public static PassStep ListensUntilTheDeadline(params IDeviceInfo[] heard)
            => new(WaitForCancellationThen(heard));

        /// <summary>
        /// A pass that never answers on its own and, when the pass timeout cancels it, returns
        /// the part it had collected instead of throwing. That is what
        /// <c>SerialDeviceFinder</c> does: it catches the
        /// cancellation and returns the port probes that already finished, so a timed-out pass
        /// arrives as a short list of real devices rather than as an exception.
        /// </summary>
        public static PassStep TimesOutReturning(params IDeviceInfo[] collectedSoFar)
            => new(WaitForCancellationThen(collectedSoFar), ResultsArePartial: true);

        /// <summary>A pass that fails.</summary>
        public static PassStep Throws(Exception error)
            => new(_ => throw error);

        private static Func<CancellationToken, Task<IReadOnlyList<IDeviceInfo>>> WaitForCancellationThen(
            IDeviceInfo[] answer)
            => async token =>
            {
                var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (token.Register(() => cancelled.TrySetResult(true)))
                {
                    await cancelled.Task.ConfigureAwait(false);
                }

                return answer;
            };

        public async Task<IReadOnlyList<IDeviceInfo>> DiscoverAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            using var pass = DiscoveryPassToken.Create(timeout, cancellationToken);
            Interlocked.Increment(ref _passesStarted);

            PassStep step;
            lock (_steps)
            {
                if (_steps.Count > 0)
                {
                    _lastStep = _steps.Dequeue();
                }

                step = _lastStep ?? Finds();
            }

            Volatile.Write(ref _lastPassWasPartial, step.ResultsArePartial ? 1 : 0);
            return await step.Run(pass.Token).ConfigureAwait(false);
        }

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// A plain <see cref="IDeviceFinder"/> — no <c>IPartialResultReporter</c> — whose pass listens
    /// until the pass token fires and then answers with the COMPLETE set for that pass. This is
    /// <c>WifiDeviceFinder</c>'s and <c>MdnsDeviceFinder</c>'s shape: discovery with no natural
    /// end, ended by the caller's token, returning a census rather than a fragment. Every pass
    /// therefore ends with the pass deadline elapsed while still being complete.
    /// </summary>
    private sealed class DeadlineAnsweringFinder : IDeviceFinder
    {
        private readonly Queue<IReadOnlyList<IDeviceInfo>> _passes;
        private IReadOnlyList<IDeviceInfo> _lastPass = Array.Empty<IDeviceInfo>();

        public DeadlineAnsweringFinder(params IReadOnlyList<IDeviceInfo>[] passes)
        {
            _passes = new Queue<IReadOnlyList<IDeviceInfo>>(passes);
        }

#pragma warning disable CS0067 // Events are part of the interface but unused by this fake.
        public event EventHandler<DeviceDiscoveredEventArgs>? DeviceDiscovered;
        public event EventHandler? DiscoveryCompleted;
#pragma warning restore CS0067

        public async Task<IReadOnlyList<IDeviceInfo>> DiscoverAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            using var pass = DiscoveryPassToken.Create(timeout, cancellationToken);
            IReadOnlyList<IDeviceInfo> answer;
            lock (_passes)
            {
                if (_passes.Count > 0)
                {
                    _lastPass = _passes.Dequeue();
                }

                answer = _lastPass;
            }

            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (pass.Token.Register(() => cancelled.TrySetResult(true)))
            {
                await cancelled.Task.ConfigureAwait(false);
            }

            return answer;
        }

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Finder that answers one scripted pass and then never answers again: every later pass waits
    /// on the pass token and throws <see cref="OperationCanceledException"/> when it fires. That
    /// breaks the <see cref="IDeviceFinder"/> contract, which the scan loop tolerates, and it is how
    /// a timed-out pass is reproduced without a wall-clock sleep.
    /// </summary>
    private sealed class TimingOutDeviceFinder : IDeviceFinder
    {
        private readonly IReadOnlyList<IDeviceInfo> _firstPassResults;
        private int _passesStarted;

        public TimingOutDeviceFinder(IReadOnlyList<IDeviceInfo> firstPassResults)
        {
            _firstPassResults = firstPassResults;
        }

        public int PassesStarted => Volatile.Read(ref _passesStarted);

#pragma warning disable CS0067 // Events are part of the interface but unused by this fake.
        public event EventHandler<DeviceDiscoveredEventArgs>? DeviceDiscovered;
        public event EventHandler? DiscoveryCompleted;
#pragma warning restore CS0067

        public async Task<IReadOnlyList<IDeviceInfo>> DiscoverAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            using var pass = DiscoveryPassToken.Create(timeout, cancellationToken);
            if (Interlocked.Increment(ref _passesStarted) == 1)
            {
                return _firstPassResults;
            }

            await Task.Delay(Timeout.Infinite, pass.Token);
            return Array.Empty<IDeviceInfo>();
        }

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Finder whose pass blocks until its cancellation token fires, then returns an empty set.
    /// Used to verify that Stop/Dispose cancel an in-flight pass instead of waiting out a large
    /// <see cref="ContinuousDiscoveryOptions.PassTimeout"/>.
    /// </summary>
    private sealed class BlockingDeviceFinder : IDeviceFinder
    {
        private int _passesStarted;

        public int PassesStarted => Volatile.Read(ref _passesStarted);
        public bool Disposed { get; private set; }

#pragma warning disable CS0067 // Events are part of the interface but unused by this fake.
        public event EventHandler<DeviceDiscoveredEventArgs>? DeviceDiscovered;
        public event EventHandler? DiscoveryCompleted;
#pragma warning restore CS0067

        public async Task<IReadOnlyList<IDeviceInfo>> DiscoverAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            using var pass = DiscoveryPassToken.Create(timeout, cancellationToken);
            Interlocked.Increment(ref _passesStarted);

            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (pass.Token.Register(() => cancelled.TrySetResult(true)))
            {
                await cancelled.Task.ConfigureAwait(false);
            }

            return Array.Empty<IDeviceInfo>();
        }

        public void Dispose() => Disposed = true;
    }

    /// <summary>
    /// Finder whose first pass ignores cancellation and stays inside <c>DiscoverAsync</c> until the
    /// test calls <see cref="ReleaseFirstPass"/>, the way a finder stuck in a slow probe does; every
    /// later pass answers at once. It records how many passes were ever in flight
    /// together and whether it was disposed under one.
    /// </summary>
    private sealed class GatedDeviceFinder : IDeviceFinder
    {
        private readonly TaskCompletionSource _firstPassGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _passesStarted;
        private int _passesInFlight;
        private int _maxConcurrentPasses;
        private int _disposeCount;
        private volatile bool _disposedDuringPass;

        public int PassesStarted => Volatile.Read(ref _passesStarted);
        public int MaxConcurrentPasses => Volatile.Read(ref _maxConcurrentPasses);
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public bool Disposed => DisposeCount > 0;
        public bool DisposedDuringPass => _disposedDuringPass;

#pragma warning disable CS0067 // Events are part of the interface but unused by this fake.
        public event EventHandler<DeviceDiscoveredEventArgs>? DeviceDiscovered;
        public event EventHandler? DiscoveryCompleted;
#pragma warning restore CS0067

        /// <summary>What every pass finds.</summary>
        public IReadOnlyList<IDeviceInfo> Finds { get; init; } = [];

        public void ReleaseFirstPass() => _firstPassGate.TrySetResult();

        public async Task<IReadOnlyList<IDeviceInfo>> DiscoverAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            var inFlight = Interlocked.Increment(ref _passesInFlight);
            int seen;
            while (inFlight > (seen = Volatile.Read(ref _maxConcurrentPasses)) &&
                   Interlocked.CompareExchange(ref _maxConcurrentPasses, inFlight, seen) != seen)
            {
            }

            try
            {
                if (Interlocked.Increment(ref _passesStarted) == 1)
                {
                    // Deliberately not observing cancellationToken.
                    await _firstPassGate.Task.ConfigureAwait(false);
                }

                return Finds;
            }
            finally
            {
                Interlocked.Decrement(ref _passesInFlight);
            }
        }

        public void Dispose()
        {
            if (Volatile.Read(ref _passesInFlight) > 0)
            {
                _disposedDuringPass = true;
            }

            Interlocked.Increment(ref _disposeCount);
        }
    }

    #endregion
}
