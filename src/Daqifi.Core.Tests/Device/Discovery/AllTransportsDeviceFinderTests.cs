using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;
using Daqifi.Core.Tests.TestSupport;
using Xunit;

namespace Daqifi.Core.Tests.Device.Discovery;

public class AllTransportsDeviceFinderTests
{
    [Fact]
    public async Task DiscoverAsync_FansOutAcrossFinders_ReturnsUnion()
    {
        var wifi = new ListDeviceFinder(new[] { Info("A", ConnectionType.Wifi) });
        var serial = new ListDeviceFinder(new[] { Info("B", ConnectionType.Serial) });
        var finder = new AllTransportsDeviceFinder(new IDeviceFinder[] { wifi, serial });

        var result = (await finder.DiscoverAsync()).ToList();

        Assert.Equal(2, result.Count);
        Assert.Contains(result, d => d.SerialNumber == "A");
        Assert.Contains(result, d => d.SerialNumber == "B");
    }

    [Fact]
    public async Task DiscoverAsync_DuplicateFromTwoFindersSameTransport_DedupedFirstWins()
    {
        // Same serial + same transport => same default identity => one entry, first finder wins.
        var first = new ListDeviceFinder(new[] { Info("DUP", ConnectionType.Serial, name: "first") });
        var second = new ListDeviceFinder(new[] { Info("DUP", ConnectionType.Serial, name: "second") });
        var finder = new AllTransportsDeviceFinder(new IDeviceFinder[] { first, second });

        var result = (await finder.DiscoverAsync()).ToList();

        Assert.Single(result);
        Assert.Equal("first", result[0].Name);
    }

    [Fact]
    public async Task DiscoverAsync_SameDeviceOnTwoTransports_KeptAsTwoEntries()
    {
        // Default identity is per-transport (issue #245): a device reachable on both USB and
        // WiFi is two genuine ways to connect, so it is intentionally NOT collapsed.
        var wifi = new ListDeviceFinder(new[] { Info("SHARED", ConnectionType.Wifi) });
        var serial = new ListDeviceFinder(new[] { Info("SHARED", ConnectionType.Serial) });
        var finder = new AllTransportsDeviceFinder(new IDeviceFinder[] { wifi, serial });

        var result = (await finder.DiscoverAsync()).ToList();

        Assert.Equal(2, result.Count);
    }

    [Fact]
    public async Task DiscoverAsync_CustomIdentitySelector_CollapsesAcrossTransports()
    {
        var wifi = new ListDeviceFinder(new[] { Info("SHARED", ConnectionType.Wifi) });
        var serial = new ListDeviceFinder(new[] { Info("SHARED", ConnectionType.Serial) });
        var finder = new AllTransportsDeviceFinder(
            new IDeviceFinder[] { wifi, serial },
            identitySelector: d => "sn:" + d.SerialNumber);

        var result = (await finder.DiscoverAsync()).ToList();

        Assert.Single(result); // both share serial "SHARED" under the custom selector
    }

    [Fact]
    public async Task DiscoverAsync_EmptyIdentitySelectorResult_FallsBackToDefault()
    {
        // Selector returns empty => must fall back to the per-transport default (which keeps
        // these two distinct), rather than collapsing everything onto one empty key.
        var a = new ListDeviceFinder(new[] { Info("A", ConnectionType.Serial) });
        var b = new ListDeviceFinder(new[] { Info("B", ConnectionType.Serial) });
        var finder = new AllTransportsDeviceFinder(
            new IDeviceFinder[] { a, b },
            identitySelector: _ => "   ");

        var result = (await finder.DiscoverAsync()).ToList();

        Assert.Equal(2, result.Count);
    }

    [Fact]
    public async Task DiscoverAsync_OneFinderThrows_OthersStillReturned()
    {
        var good = new ListDeviceFinder(new[] { Info("OK", ConnectionType.Serial) });
        var bad = new ListDeviceFinder(Array.Empty<IDeviceInfo>(), throwOnDiscover: new InvalidOperationException("wifi down"));
        var finder = new AllTransportsDeviceFinder(new IDeviceFinder[] { bad, good });

        var result = (await finder.DiscoverAsync()).ToList();

        Assert.Single(result);
        Assert.Equal("OK", result[0].SerialNumber);
    }

    [Fact]
    public async Task DiscoverAsync_RaisesDeviceDiscoveredPerUnique_AndCompletedOnce()
    {
        var wifi = new ListDeviceFinder(new[] { Info("A", ConnectionType.Wifi) });
        var serial = new ListDeviceFinder(new[] { Info("B", ConnectionType.Serial) });
        var finder = new AllTransportsDeviceFinder(new IDeviceFinder[] { wifi, serial });

        var discovered = new List<string>();
        var completed = 0;
        finder.DeviceDiscovered += (_, e) => discovered.Add(e.DeviceInfo.SerialNumber);
        finder.DiscoveryCompleted += (_, _) => completed++;

        await finder.DiscoverAsync();

        Assert.Equal(new[] { "A", "B" }, discovered.OrderBy(s => s).ToArray());
        Assert.Equal(1, completed);
    }

    [Fact]
    public async Task DiscoverAsync_Cancelled_PropagatesCancellation()
    {
        var finder = new AllTransportsDeviceFinder(
            new IDeviceFinder[] { new ListDeviceFinder(Array.Empty<IDeviceInfo>(), observeCancellation: true) });
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => finder.DiscoverAsync(cancellationToken: cts.Token));
    }

    [Fact]
    public void Dispose_CallerSuppliedFinders_AreNotDisposed()
    {
        var supplied = new ListDeviceFinder(Array.Empty<IDeviceInfo>());
        var finder = new AllTransportsDeviceFinder(new IDeviceFinder[] { supplied });

        finder.Dispose();

        Assert.False(supplied.Disposed); // caller owns supplied finders
    }

    [Fact]
    public async Task DiscoverAsync_AfterDispose_Throws()
    {
        var finder = new AllTransportsDeviceFinder(
            new IDeviceFinder[] { new ListDeviceFinder(Array.Empty<IDeviceInfo>()) });
        finder.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => finder.DiscoverAsync());
    }

    [Fact]
    public void Constructor_NullFinders_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new AllTransportsDeviceFinder(null!));
    }

    [Fact]
    public void Constructor_EmptyFinders_Throws()
    {
        Assert.Throws<ArgumentException>(() => new AllTransportsDeviceFinder(Array.Empty<IDeviceFinder>()));
    }

    [Fact]
    public void Constructor_ContainsNull_Throws()
    {
        Assert.Throws<ArgumentException>(() => new AllTransportsDeviceFinder(new IDeviceFinder[] { null! }));
    }

    [Fact]
    public async Task CreateDefault_HonorsCallerCancellation()
    {
        // CreateDefault wires the real WiFi + serial finders; a cancelled token must surface
        // rather than hanging on the WiFi browse (which otherwise runs until cancelled).
        using var finder = AllTransportsDeviceFinder.CreateDefault();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => finder.DiscoverAsync(cancellationToken: cts.Token));
    }

    [Fact]
    public async Task DiscoverAsync_ThrowingDeviceDiscoveredSubscriber_StillReturnsAllAndCompletes()
    {
        var a = new ListDeviceFinder(new[] { Info("A", ConnectionType.Wifi) });
        var b = new ListDeviceFinder(new[] { Info("B", ConnectionType.Serial) });
        var finder = new AllTransportsDeviceFinder(new IDeviceFinder[] { a, b });

        finder.DeviceDiscovered += (_, _) => throw new InvalidOperationException("boom");
        var completed = 0;
        finder.DiscoveryCompleted += (_, _) => completed++;

        // A throwing subscriber must not abort the dedup loop or skip DiscoveryCompleted.
        var result = (await finder.DiscoverAsync()).ToList();

        Assert.Equal(2, result.Count);
        Assert.Equal(1, completed);
    }

    [Fact]
    public async Task DiscoverAsync_ThrowingSubscriber_DoesNotStarveTheSubscribersAfterIt()
    {
        var wifi = new ListDeviceFinder(new[] { Info("A", ConnectionType.Wifi) });
        var serial = new ListDeviceFinder(new[] { Info("B", ConnectionType.Serial) });
        using var finder = new AllTransportsDeviceFinder(new IDeviceFinder[] { wifi, serial });
        var discovered = new List<string>();
        var completed = 0;
        finder.DeviceDiscovered += (_, _) => throw new InvalidOperationException("boom");
        finder.DeviceDiscovered += (_, e) => discovered.Add(e.DeviceInfo.SerialNumber);
        finder.DiscoveryCompleted += (_, _) => throw new InvalidOperationException("boom");
        finder.DiscoveryCompleted += (_, _) => completed++;

        await finder.DiscoverAsync();

        Assert.Equal(["A", "B"], discovered.Order());
        Assert.Equal(1, completed);
    }

    [Fact]
    public async Task DiscoverAsync_Timeout_FinderThrowsCancellation_ReturnsOthersAndCompletes()
    {
        // A finder that breaks the contract by throwing OperationCanceledException on its timeout
        // must not take the other transports' results with it. What it would have found is missing
        // from the list, so continuous discovery must not read that list as a census.
        var throwsOce = new ListDeviceFinder(new[] { Info("A", ConnectionType.Wifi) }, throwOnDiscover: new OperationCanceledException());
        var ok = new ListDeviceFinder(new[] { Info("B", ConnectionType.Serial) });
        var finder = new AllTransportsDeviceFinder(new IDeviceFinder[] { throwsOce, ok });

        var completed = 0;
        finder.DiscoveryCompleted += (_, _) => completed++;

        var result = (await finder.DiscoverAsync(TimeSpan.FromMilliseconds(50))).ToList();

        Assert.Single(result);
        Assert.Equal("B", result[0].SerialNumber);
        Assert.Equal(1, completed);
        Assert.True(((IPartialResultReporter)finder).TakeResultsWerePartialFromLastPass());
        Assert.False(((IPartialResultReporter)finder).TakeResultsWerePartialFromLastPass());
    }

    [Fact]
    public async Task DiscoverAsync_CancelledWhileATransportFails_ThrowsCancellationAndRaisesCompleted()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var finder = new AllTransportsDeviceFinder(new IDeviceFinder[]
        {
            new ListDeviceFinder([], throwOnDiscover: new InvalidOperationException("socket closed")),
            new ListDeviceFinder([Info("B", ConnectionType.Serial)])
        });
        var completed = 0;
        finder.DiscoveryCompleted += (_, _) => completed++;

        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => finder.DiscoverAsync(TimeSpan.FromSeconds(1), cts.Token));

        Assert.Equal(cts.Token, canceled.CancellationToken);
        Assert.Equal(1, completed);
    }

    [Fact]
    public async Task DiscoverAsync_PassesTimeoutThrough_AndRejectsAnInvalidOne()
    {
        var inner = new ListDeviceFinder([]);
        var finder = new AllTransportsDeviceFinder(new IDeviceFinder[] { inner });

        await finder.DiscoverAsync();
        Assert.Null(inner.LastTimeout);

        await finder.DiscoverAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.FromSeconds(2), inner.LastTimeout);

        var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => finder.DiscoverAsync(TimeSpan.FromSeconds(-5)));
        Assert.Equal("timeout", ex.ParamName);
    }

    // The isolation catches write the caught exception into a trace line. Composed eagerly, an
    // exception whose ToString throws escaped the very catch meant to contain it.

    [Fact]
    public async Task DiscoverAsync_SubscriberExceptionThatCannotRenderItself_StillReturnsAllAndCompletes()
    {
        var a = new ListDeviceFinder(new[] { Info("A", ConnectionType.Wifi) });
        var b = new ListDeviceFinder(new[] { Info("B", ConnectionType.Serial) });
        var finder = new AllTransportsDeviceFinder(new IDeviceFinder[] { a, b });

        finder.DeviceDiscovered += (_, _) => throw new UnrenderableException();
        var completed = 0;
        finder.DiscoveryCompleted += (_, _) => completed++;

        var result = (await finder.DiscoverAsync()).ToList();

        Assert.Equal(2, result.Count);
        Assert.Equal(1, completed);
    }

    [Fact]
    public async Task DiscoverAsync_FinderExceptionThatCannotRenderItself_OthersStillReturned()
    {
        var bad = new ListDeviceFinder(Array.Empty<IDeviceInfo>(), throwOnDiscover: new UnrenderableException());
        var good = new ListDeviceFinder(new[] { Info("OK", ConnectionType.Serial) });
        var finder = new AllTransportsDeviceFinder(new IDeviceFinder[] { bad, good });

        var result = (await finder.DiscoverAsync()).ToList();

        Assert.Equal("OK", Assert.Single(result).SerialNumber);
    }

    [Fact]
    public async Task DiscoverAsync_Timeout_FinderExceptionThatCannotRenderItself_OthersStillReturned()
    {
        var bad = new ListDeviceFinder(Array.Empty<IDeviceInfo>(), throwOnDiscover: new UnrenderableException());
        var good = new ListDeviceFinder(new[] { Info("OK", ConnectionType.Serial) });
        var finder = new AllTransportsDeviceFinder(new IDeviceFinder[] { bad, good });

        var result = (await finder.DiscoverAsync(TimeSpan.FromMilliseconds(50))).ToList();

        Assert.Equal("OK", Assert.Single(result).SerialNumber);
    }

    // ---- DeviceDiscovered while the pass runs (issue #1262) ----

    // Bounds a wait that only a broken finder reaches.
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task DiscoverAsync_OneTransportStillListening_AnnouncesTheOtherTransportsDeviceNow()
    {
        var wifiWindow = new TaskCompletionSource();
        var usbDevice = Info("USB", ConnectionType.Serial);
        var wifiDevice = Info("WIFI", ConnectionType.Wifi);
        var wifi = new LiveDeviceFinder(async (self, _) =>
        {
            await wifiWindow.Task;
            self.Raise(wifiDevice);
            return [wifiDevice];
        });
        var usb = new LiveDeviceFinder((self, _) =>
        {
            self.Raise(usbDevice);
            return Task.FromResult<IReadOnlyList<IDeviceInfo>>([usbDevice]);
        });
        var finder = new AllTransportsDeviceFinder([wifi, usb]);
        var announced = new List<IDeviceInfo>();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        finder.DeviceDiscovered += (_, e) =>
        {
            announced.Add(e.DeviceInfo);
            first.TrySetResult();
        };

        var pass = finder.DiscoverAsync();
        await first.Task.WaitAsync(Guard);
        Assert.False(pass.IsCompleted);
        wifiWindow.SetResult();
        var devices = await pass.WaitAsync(Guard);

        // The events come in the order of discovery, the list in the order of the finders.
        Assert.Equal([usbDevice, wifiDevice], announced);
        Assert.Equal([wifiDevice, usbDevice], devices);
    }

    [Fact]
    public async Task DiscoverAsync_RealSerialFinder_IsAnnouncedWhileAnotherTransportListens()
    {
        // The composite recognizes its own pass by what flows with the call, so check that it does
        // flow through a real finder's probe tasks.
        var window = new TaskCompletionSource();
        var listening = new LiveDeviceFinder(async (_, _) =>
        {
            await window.Task;
            return [];
        });
        using var serial = new SerialDeviceFinder(
            115200,
            NullUsbPortDescriptorProvider.Instance,
            () => ["COM_COMPOSITE_1262"],
            NullUsbLocationProvider.Instance,
            async (_, _) =>
            {
                await Task.Yield();
                return Info("USB", ConnectionType.Serial);
            });
        var finder = new AllTransportsDeviceFinder([listening, serial]);
        var announced = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        finder.DeviceDiscovered += (_, e) => announced.TrySetResult(e.DeviceInfo.SerialNumber);

        var pass = finder.DiscoverAsync();

        Assert.Equal("USB", await announced.Task.WaitAsync(Guard));
        Assert.False(pass.IsCompleted);
        window.SetResult();
        Assert.Single(await pass.WaitAsync(Guard));
    }

    [Fact]
    public async Task DiscoverAsync_TwoFindersReportOneIdentity_AnnouncesTheFirstReportAndListsTheFirstFinder()
    {
        var announced = new List<string>();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowDevice = Info("SHARED", ConnectionType.Wifi, name: "wifi");
        var fastDevice = Info("SHARED", ConnectionType.Serial, name: "usb");
        var slow = new LiveDeviceFinder(async (self, _) =>
        {
            await first.Task;
            self.Raise(slowDevice);
            return [slowDevice];
        });
        var fast = new LiveDeviceFinder((self, _) =>
        {
            self.Raise(fastDevice);
            return Task.FromResult<IReadOnlyList<IDeviceInfo>>([fastDevice]);
        });
        var finder = new AllTransportsDeviceFinder([slow, fast], d => d.SerialNumber);
        finder.DeviceDiscovered += (_, e) =>
        {
            announced.Add(e.DeviceInfo.Name);
            first.TrySetResult();
        };

        var devices = await finder.DiscoverAsync().WaitAsync(Guard);

        Assert.Equal(["usb"], announced);
        Assert.Equal("wifi", Assert.Single(devices).Name);
    }

    [Fact]
    public async Task DiscoverAsync_ManyFindersRaiseAtOnce_HandlersRunOneAtATimeAndOncePerDevice()
    {
        const int finderCount = 8;
        const int perFinder = 25;
        var finders = Enumerable.Range(0, finderCount).Select(f => new LiveDeviceFinder(async (self, _) =>
        {
            var devices = Enumerable.Range(0, perFinder)
                .Select(d => (IDeviceInfo)Info($"{f}-{d}", ConnectionType.Serial)).ToList();
            await Task.WhenAll(devices.Select(d => Task.Run(() => self.Raise(d))));
            return devices;
        })).ToList();
        var finder = new AllTransportsDeviceFinder(finders);
        var running = 0;
        var overlapped = false;
        var announced = new List<string>();
        finder.DeviceDiscovered += (_, e) =>
        {
            overlapped |= Interlocked.Increment(ref running) != 1;
            Thread.Yield();
            announced.Add(e.DeviceInfo.SerialNumber);
            Interlocked.Decrement(ref running);
        };

        var devices = await finder.DiscoverAsync().WaitAsync(Guard);

        Assert.False(overlapped);
        Assert.Equal(finderCount * perFinder, devices.Count);
        Assert.Equal(devices.Select(d => d.SerialNumber).Order(), announced.Order());
    }

    [Fact]
    public async Task DiscoverAsync_HandlerBlocks_TheFindersStillRunToTheirEnd()
    {
        // The WiFi finder raises its event under its own lock, from its receive loop. A handler that
        // waits for something the finder does next must not stop the finder from doing it.
        var finderEnded = new ManualResetEventSlim();
        var device = Info("A", ConnectionType.Wifi);
        var wifi = new LiveDeviceFinder((self, _) =>
        {
            lock (self)
            {
                self.Raise(device);
            }

            finderEnded.Set();
            return Task.FromResult<IReadOnlyList<IDeviceInfo>>([device]);
        });
        var finder = new AllTransportsDeviceFinder([wifi]);
        var sawTheEnd = false;
        var completedAfterHandler = false;
        finder.DeviceDiscovered += (_, _) => sawTheEnd = finderEnded.Wait(Guard);
        finder.DiscoveryCompleted += (_, _) => completedAfterHandler = sawTheEnd;

        await finder.DiscoverAsync().WaitAsync(Guard * 2);

        Assert.True(sawTheEnd, "the handler held the finder up");
        Assert.True(completedAfterHandler);
    }

    [Fact]
    public async Task DiscoverAsync_LiveHandlerThrows_StillAnnouncesAndReturnsTheRest()
    {
        var devices = new IDeviceInfo[] { Info("A", ConnectionType.Serial), Info("B", ConnectionType.Serial) };
        var finder = new AllTransportsDeviceFinder([LiveDeviceFinder.Finding(devices)]);
        var announced = 0;
        finder.DeviceDiscovered += (_, _) =>
        {
            announced++;
            throw new InvalidOperationException("boom");
        };

        Assert.Equal(devices, await finder.DiscoverAsync().WaitAsync(Guard));
        Assert.Equal(2, announced);
    }

    [Fact]
    public async Task DiscoverAsync_FinderRaisesLate_TheEventDoesNotReachTheNextPass()
    {
        // A probe that the first pass gave up on can finish, and raise its event, at any time after.
        ExecutionContext? firstPass = null;
        var passes = 0;
        var secondPassEnds = new TaskCompletionSource();
        var usb = new LiveDeviceFinder(async (_, _) =>
        {
            if (++passes == 1)
            {
                firstPass = ExecutionContext.Capture();
                return [];
            }

            await secondPassEnds.Task;
            return [];
        });
        var finder = new AllTransportsDeviceFinder([usb]);
        var announced = 0;
        finder.DeviceDiscovered += (_, _) => Interlocked.Increment(ref announced);
        await finder.DiscoverAsync().WaitAsync(Guard);
        void RaiseLate() => ExecutionContext.Run(
            firstPass!, _ => usb.Raise(Info("GONE", ConnectionType.Serial)), null);

        RaiseLate();
        var second = finder.DiscoverAsync();
        RaiseLate();
        secondPassEnds.SetResult();

        Assert.Empty(await second.WaitAsync(Guard));
        Assert.Equal(0, Volatile.Read(ref announced));
    }

    [Fact]
    public async Task DiscoverAsync_TwoPassesAtOnce_EachAnnouncesOnlyWhatItsOwnFindersFound()
    {
        var bothRunning = new TaskCompletionSource();
        var passes = 0;
        var usb = new LiveDeviceFinder(async (self, _) =>
        {
            var pass = Interlocked.Increment(ref passes);
            if (pass == 2)
            {
                bothRunning.SetResult();
            }

            await bothRunning.Task;
            var device = Info($"pass-{pass}", ConnectionType.Serial);
            self.Raise(device);
            return [device];
        });
        var finder = new AllTransportsDeviceFinder([usb]);
        var announced = new System.Collections.Concurrent.ConcurrentQueue<string>();
        finder.DeviceDiscovered += (_, e) => announced.Enqueue(e.DeviceInfo.SerialNumber);

        await Task.WhenAll(finder.DiscoverAsync(), finder.DiscoverAsync()).WaitAsync(Guard);

        Assert.Equal(["pass-1", "pass-2"], announced.Order());
    }

    [Fact]
    public async Task DiscoverAsync_HandlerCancelsThePass_NothingMoreIsAnnounced()
    {
        using var cts = new CancellationTokenSource();
        var usb = new LiveDeviceFinder(async (self, token) =>
        {
            self.Raise(Info("A", ConnectionType.Serial));
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ContinueWith(_ => { }, TaskScheduler.Default);
            self.Raise(Info("B", ConnectionType.Serial));
            return [Info("A", ConnectionType.Serial), Info("B", ConnectionType.Serial)];
        });
        var finder = new AllTransportsDeviceFinder([usb]);
        var announced = new List<string>();
        finder.DeviceDiscovered += (_, e) =>
        {
            announced.Add(e.DeviceInfo.SerialNumber);
            cts.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => finder.DiscoverAsync(cancellationToken: cts.Token).WaitAsync(Guard));

        Assert.Equal(["A"], announced);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task DiscoverAsync_HandlerCancels_TheFinderHasAlreadyFoundEverything_ThrowsAfterOneEvent(
        bool live, int deviceCount)
    {
        using var cts = new CancellationTokenSource();
        var devices = Enumerable.Range(0, deviceCount)
            .Select(i => (IDeviceInfo)Info($"D{i}", ConnectionType.Serial)).ToArray();
        IDeviceFinder inner = live ? LiveDeviceFinder.Finding(devices) : new ListDeviceFinder(devices);
        var finder = new AllTransportsDeviceFinder([inner]);
        var announced = new List<string>();
        var completed = 0;
        finder.DeviceDiscovered += (_, e) =>
        {
            announced.Add(e.DeviceInfo.SerialNumber);
            cts.Cancel();
        };
        finder.DiscoveryCompleted += (_, _) => completed++;

        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => finder.DiscoverAsync(cancellationToken: cts.Token));

        Assert.Equal(cts.Token, canceled.CancellationToken);
        Assert.Equal(["D0"], announced);
        Assert.Equal(1, completed);
    }

    [Fact]
    public async Task DiscoverAsync_LeavesNoHandlerOnTheFinders()
    {
        // The caller owns these finders and can use them for longer than the composite.
        var working = LiveDeviceFinder.Finding(Info("A", ConnectionType.Serial));
        var failing = new LiveDeviceFinder((_, _) => throw new InvalidOperationException("wifi down"));
        var finder = new AllTransportsDeviceFinder([working, failing]);

        await finder.DiscoverAsync().WaitAsync(Guard);

        Assert.False(working.HasDeviceDiscoveredHandlers);
        Assert.False(failing.HasDeviceDiscoveredHandlers);
    }

    [Fact]
    public async Task ContinuousDiscovery_OverLiveFinders_AnnouncesTheDeviceOnceAcrossPasses()
    {
        var passes = 0;
        var device = Info("A", ConnectionType.Serial);
        var usb = new LiveDeviceFinder((self, _) =>
        {
            self.Raise(device);
            Interlocked.Increment(ref passes);
            return Task.FromResult<IReadOnlyList<IDeviceInfo>>([device]);
        });
        await using var continuous = new ContinuousDeviceFinder(
            new AllTransportsDeviceFinder([usb]),
            new ContinuousDiscoveryOptions { Interval = TimeSpan.FromMilliseconds(10) });
        var announced = 0;
        continuous.DeviceDiscovered += (_, _) => Interlocked.Increment(ref announced);

        continuous.Start();
        await WaitUntil.ThatAsync(() => Volatile.Read(ref passes) >= 3, "the passes never ran");
        await continuous.StopAsync();

        Assert.Equal(1, Volatile.Read(ref announced));
        Assert.Single(continuous.Devices);
    }

    // ---- DaqifiDeviceFactory.DiscoverAndConnectAsync selection paths ----

    [Fact]
    public async Task DiscoverAndConnectAsync_NoDeviceFound_Throws()
    {
        var empty = new ListDeviceFinder(Array.Empty<IDeviceInfo>());
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => DaqifiDeviceFactory.DiscoverAndConnectAsync(finder: empty));
    }

    [Fact]
    public async Task DiscoverAndConnectAsync_FilterMatchesNothing_Throws()
    {
        var finder = new ListDeviceFinder(new[] { Info("A", ConnectionType.Serial) });
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => DaqifiDeviceFactory.DiscoverAndConnectAsync(
                filter: d => d.SerialNumber == "does-not-exist",
                finder: finder));
    }

    [Fact]
    public async Task DiscoverAndConnectAsync_AlreadyCancelled_Throws()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => DaqifiDeviceFactory.DiscoverAndConnectAsync(
                finder: new ListDeviceFinder(Array.Empty<IDeviceInfo>()),
                cancellationToken: cts.Token));
    }

    // ---- DiscoverAndConnectAsync ends the pass at the first match (issue #1262) ----
    // The boards are WiFi boards on one loopback listener, told apart by the name the device takes.

    private static DeviceConnectionOptions BareConnect(ulong? expectedSerialNumber = null) => new()
    {
        ConnectionRetry = new ConnectionRetryOptions { Enabled = false, ConnectionTimeout = Guard },
        InitializeDevice = false,
        ExpectedSerialNumber = expectedSerialNumber
    };

    private static async Task WithListenerAsync(Func<int, Task> test)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await test(((IPEndPoint)listener.LocalEndpoint).Port);
    }

    private static FakeDeviceInfo Board(string serial, int port, string? name = null)
    {
        var info = Info(serial, ConnectionType.Wifi, name ?? "board-" + serial);
        info.IpAddress = IPAddress.Loopback;
        info.Port = port;
        return info;
    }

    /// <summary>A finder that announces its devices and then listens until its pass must end.</summary>
    private static LiveDeviceFinder Listening(Action? ended = null, params IDeviceInfo[] devices)
        => new(async (self, token) =>
        {
            foreach (var device in devices)
            {
                self.Raise(device);
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await Task.Yield();
            ended?.Invoke();
            token.ThrowIfCancellationRequested();
            return devices;
        });

    [Fact]
    public Task DiscoverAndConnectAsync_FirstMatch_ConnectsOnceEveryFinderHasEnded() => WithListenerAsync(async port =>
    {
        // Neither finder ever ends by itself, so only the match can end this pass.
        var ended = 0;
        var endedAtConnect = -1;
        var board = Board("1", port);
        board.AddressRead = () => endedAtConnect = Volatile.Read(ref ended);
        var usb = Listening(() => Interlocked.Increment(ref ended), board);
        var wifi = Listening(() => Interlocked.Increment(ref ended));
        using var finder = new AllTransportsDeviceFinder([wifi, usb]);

        await using var device = await DaqifiDeviceFactory
            .DiscoverAndConnectAsync(null, Timeout.InfiniteTimeSpan, BareConnect(), finder).WaitAsync(Guard);

        Assert.Equal("board-1", device.Name);
        Assert.Equal(2, endedAtConnect);
        Assert.False(usb.HasDeviceDiscoveredHandlers);
        Assert.False(wifi.HasDeviceDiscoveredHandlers);
    });

    [Fact]
    public Task DiscoverAndConnectAsync_RealSerialFinder_AHungPortDoesNotDelayTheConnect() => WithListenerAsync(async port =>
    {
        var hung = new TaskCompletionSource<IDeviceInfo?>();
        using var serial = new SerialDeviceFinder(
            115200,
            NullUsbPortDescriptorProvider.Instance,
            () => ["COM_HUNG_1262", "COM_OK_1262"],
            NullUsbLocationProvider.Instance,
            (name, _) => name == "COM_OK_1262" ? Task.FromResult<IDeviceInfo?>(Board("1", port)) : hung.Task)
        {
            PortProbeHardTimeoutMs = 60_000
        };

        await using var device = await DaqifiDeviceFactory
            .DiscoverAndConnectAsync(null, Timeout.InfiniteTimeSpan, BareConnect(), serial).WaitAsync(Guard);

        hung.SetResult(null);
        Assert.Equal("board-1", device.Name);
    });

    [Fact]
    public Task DiscoverAndConnectAsync_SeveralMatch_TakesTheFirstToAnswer() => WithListenerAsync(async port =>
    {
        var late = Board("1", port);
        var early = Board("2", port);
        var answered = new TaskCompletionSource();
        var first = new LiveDeviceFinder(async (self, _) =>
        {
            await answered.Task;
            self.Raise(late);
            return [late];
        });
        var second = new LiveDeviceFinder((self, _) =>
        {
            self.Raise(early);
            answered.SetResult();
            return Task.FromResult<IReadOnlyList<IDeviceInfo>>([early]);
        });
        using var finder = new AllTransportsDeviceFinder([first, second]);

        await using var device = await DaqifiDeviceFactory
            .DiscoverAndConnectAsync(options: BareConnect(), finder: finder).WaitAsync(Guard);

        Assert.Equal("board-2", device.Name);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DiscoverAndConnectAsync_NamedBoardAnswersLast_IsTheOneConnected(bool byFilter) => WithListenerAsync(async port =>
    {
        // Another board, and one that reports no serial number that can be compared, answer first. The
        // second of them can be the expected board, so only the filter passes it over.
        var finder = byFilter
            ? Listening(null, Board("1", port), Board("", port), Board("2", port))
            : Listening(null, Board("1", port), Board("2", port));

        await using var device = await DaqifiDeviceFactory.DiscoverAndConnectAsync(
            byFilter ? d => d.SerialNumber == "2" : null,
            Timeout.InfiniteTimeSpan,
            BareConnect(byFilter ? null : 2),
            finder).WaitAsync(Guard);

        Assert.Equal("board-2", device.Name);
    });

    [Fact]
    public Task DiscoverAndConnectAsync_OnlyAnotherBoardThanExpected_IsLeftToInitializationToReject() => WithListenerAsync(async port =>
    {
        // Initialization is what tells the caller which board answered instead.
        var finder = LiveDeviceFinder.Finding(Board("1", port));

        await using var device = await DaqifiDeviceFactory
            .DiscoverAndConnectAsync(options: BareConnect(2), finder: finder).WaitAsync(Guard);

        Assert.Equal("board-1", device.Name);
        Assert.Equal(2UL, device.ExpectedSerialNumber);
    });

    [Fact]
    public Task DiscoverAndConnectAsync_MatchIsOnlyInTheList_IsConnectedAndEachDeviceIsFilteredOnce() => WithListenerAsync(async port =>
    {
        // One board on two transports, merged by the selector: the event names the report that came
        // first, the list the one from the finder that comes first.
        var listed = Board("1", port, "listed");
        var announced = Board("1", port, "announced");
        var answered = new TaskCompletionSource();
        var first = new LiveDeviceFinder(async (self, _) =>
        {
            await answered.Task;
            self.Raise(listed);
            return [listed];
        });
        var second = new LiveDeviceFinder((self, _) =>
        {
            self.Raise(announced);
            answered.SetResult();
            return Task.FromResult<IReadOnlyList<IDeviceInfo>>([announced]);
        });
        var silent = new ListDeviceFinder([Board("2", port, "silent")]);
        using var finder = new AllTransportsDeviceFinder([silent, first, second], d => d.SerialNumber);
        var filtered = new List<string>();

        await using var device = await DaqifiDeviceFactory.DiscoverAndConnectAsync(
            d =>
            {
                filtered.Add(d.Name);
                return d.Name == "listed";
            },
            options: BareConnect(),
            finder: finder).WaitAsync(Guard);

        Assert.Equal("listed", device.Name);
        Assert.Equal(["announced", "silent", "listed"], filtered);
    });

    [Fact]
    public async Task DiscoverAndConnectAsync_ConnectFails_ThrowsTheConnectionErrorAndTriesNoOther()
    {
        int closedPort;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            closedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        var otherTried = false;
        var other = Board("2", closedPort);
        other.AddressRead = () => otherTried = true;
        var finder = Listening(null, Board("1", closedPort), other);

        await Assert.ThrowsAsync<SocketException>(() => DaqifiDeviceFactory
            .DiscoverAndConnectAsync(null, Timeout.InfiniteTimeSpan, BareConnect(), finder).WaitAsync(Guard * 2));

        Assert.False(otherTried);
        Assert.False(finder.HasDeviceDiscoveredHandlers);
    }

    [Fact]
    public async Task DiscoverAndConnectAsync_CallerCancelsMidPass_ThrowsAfterThePassEnded()
    {
        using var cts = new CancellationTokenSource();
        var ended = false;
        var finder = Listening(() => ended = true, Info("1", ConnectionType.Wifi));

        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DaqifiDeviceFactory.DiscoverAndConnectAsync(
            _ =>
            {
                cts.Cancel();
                return true;
            },
            Timeout.InfiniteTimeSpan,
            BareConnect(),
            finder,
            cts.Token).WaitAsync(Guard));

        Assert.Equal(cts.Token, canceled.CancellationToken);
        Assert.True(ended);
        Assert.False(finder.HasDeviceDiscoveredHandlers);
    }

    [Fact]
    public async Task DiscoverAndConnectAsync_TimeoutWithoutAMatch_ThrowsNoMatch()
    {
        var device = Info("1", ConnectionType.Wifi);
        var finder = new LiveDeviceFinder(async (self, _) =>
        {
            self.Raise(device);
            await Task.Yield();
            return [device]; // How every finder answers its timeout.
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => DaqifiDeviceFactory
            .DiscoverAndConnectAsync(d => d.SerialNumber == "2", options: BareConnect(), finder: finder).WaitAsync(Guard));
    }

    [Fact]
    public async Task DiscoverAndConnectAsync_FilterThrows_EndsThePassAndThrowsIt()
    {
        var ended = false;
        var finder = Listening(() => ended = true, Info("1", ConnectionType.Wifi));

        await Assert.ThrowsAsync<FormatException>(() => DaqifiDeviceFactory.DiscoverAndConnectAsync(
            _ => throw new FormatException("filter"), Timeout.InfiniteTimeSpan, BareConnect(), finder).WaitAsync(Guard));

        Assert.True(ended);
        Assert.False(finder.HasDeviceDiscoveredHandlers);
    }

    [Fact]
    public async Task DiscoverAndConnectAsync_IdentitySelectorThrows_ThrowsIt()
    {
        using var finder = new AllTransportsDeviceFinder(
            [LiveDeviceFinder.Finding(Info("1", ConnectionType.Wifi))], _ => throw new FormatException("selector"));

        await Assert.ThrowsAsync<FormatException>(() => DaqifiDeviceFactory
            .DiscoverAndConnectAsync(options: BareConnect(), finder: finder).WaitAsync(Guard));
    }

    [Fact]
    public async Task DiscoverAndConnectAsync_TransportFails_ThrowsItsException()
    {
        var finder = new LiveDeviceFinder((_, _) => throw new IOException("no ports"));

        await Assert.ThrowsAsync<IOException>(() => DaqifiDeviceFactory
            .DiscoverAndConnectAsync(options: BareConnect(), finder: finder).WaitAsync(Guard));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiscoverAndConnectAsync_SelectorFailsOnTheSecondDevice_ThrowsWithoutConnecting(bool live)
    {
        // The filter holds the match back until the selector has failed, so the stop comes too late to
        // hide the failure.
        using var selectorFailed = new ManualResetEventSlim();
        var connectTried = false;
        var board = Info("1", ConnectionType.Wifi);
        board.AddressRead = () => connectTried = true;
        IDeviceInfo[] devices = [board, Info("2", ConnectionType.Wifi)];
        using var finder = new AllTransportsDeviceFinder(
            [live ? LiveDeviceFinder.Finding(devices) : new ListDeviceFinder(devices)],
            d =>
            {
                if (d.SerialNumber == "1")
                {
                    return "1";
                }

                selectorFailed.Set();
                throw new FormatException("selector");
            });

        await Assert.ThrowsAsync<FormatException>(() => DaqifiDeviceFactory.DiscoverAndConnectAsync(
            _ => selectorFailed.Wait(Guard), Timeout.InfiniteTimeSpan, BareConnect(), finder).WaitAsync(Guard * 2));

        Assert.False(connectTried);
    }

    [Fact]
    public async Task DiscoverAndConnectAsync_FinderAnnouncesAMatchAndThenFails_ThrowsWithoutConnecting()
    {
        var connectTried = false;
        var board = Info("1", ConnectionType.Wifi);
        board.AddressRead = () => connectTried = true;
        var finder = new LiveDeviceFinder((self, _) =>
        {
            self.Raise(board);
            throw new IOException("ports went away");
        });

        await Assert.ThrowsAsync<IOException>(() => DaqifiDeviceFactory
            .DiscoverAndConnectAsync(options: BareConnect(), finder: finder).WaitAsync(Guard));

        Assert.False(connectTried);
    }

    [Fact]
    public Task DiscoverAndConnectAsync_FinderBreaksOnlyBecauseItWasStopped_Connects() => WithListenerAsync(async port =>
    {
        // The stop can close a port or a socket under a finder. DeviceFinderBase, which every built-in
        // transport finder uses, reports that as the cancellation it is.
        using var finder = new BreaksWhenStoppedFinder(Board("1", port));

        await using var device = await DaqifiDeviceFactory
            .DiscoverAndConnectAsync(null, Timeout.InfiniteTimeSpan, BareConnect(), finder).WaitAsync(Guard);

        Assert.True(finder.Broke);
        Assert.Equal("board-1", device.Name);
    });

    [Fact]
    public Task DiscoverAndConnectAsync_SharedFinderRaisesForAnEarlierPass_IsNotTaken() => WithListenerAsync(async port =>
    {
        ExecutionContext? earlierPass = null;
        var finder = new LiveDeviceFinder((self, _) =>
        {
            if (earlierPass == null)
            {
                earlierPass = ExecutionContext.Capture();
                return Task.FromResult<IReadOnlyList<IDeviceInfo>>([]);
            }

            ExecutionContext.Run(earlierPass, _ => self.Raise(Board("1", port)), null);
            var board = Board("2", port);
            self.Raise(board);
            return Task.FromResult<IReadOnlyList<IDeviceInfo>>([board]);
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => DaqifiDeviceFactory
            .DiscoverAndConnectAsync(options: BareConnect(), finder: finder).WaitAsync(Guard));

        await using var device = await DaqifiDeviceFactory
            .DiscoverAndConnectAsync(options: BareConnect(), finder: finder).WaitAsync(Guard);

        Assert.Equal("board-2", device.Name);
    });

    #region Helpers

    private static FakeDeviceInfo Info(string serial, ConnectionType type, string? name = null) => new()
    {
        SerialNumber = serial,
        ConnectionType = type,
        Name = name ?? serial,
    };

    #region Busy-port forwarding (#532)

    [Fact]
    public void BusyPorts_AreForwardedFromTheConstituentThatReportsThem()
    {
        // ContinuousDeviceFinder asks the finder it DIRECTLY wraps for busy ports:
        //   (_finder as IBusyPortReporter)?.BusyPortsFromLastPass
        // and the documented way to build continuous all-transport discovery is to wrap this
        // composite. So if the composite does not carry the signal, the cast yields null, the
        // rescue never runs, and a device whose port the app itself holds is reported lost --
        // #532, unfixed, on the one path most callers actually use.
        //
        // The `as` (rather than a direct cast) is deliberate: it is what the consumer does,
        // and it compiles whether or not the composite implements the interface, so this test
        // fails by ASSERTION on the unfixed code rather than by not building.
        var reporting = new BusyReportingFinder("COM3", "usb:1-1.2");
        IDeviceFinder composite = new AllTransportsDeviceFinder(
            new IDeviceFinder[] { new ListDeviceFinder(Enumerable.Empty<IDeviceInfo>()), reporting });

        var reporter = composite as IBusyPortReporter;

        Assert.NotNull(reporter);
        var ports = reporter!.TakeBusyPortsFromLastPass();
        Assert.Equal(new[] { "COM3" }, ports.Select(p => p.PortName));
        Assert.Equal("usb:1-1.2", ports.Single().LocationKey);
    }

    [Fact]
    public void BusyPorts_AggregateAcrossConstituentsAndIgnoreNonReporters()
    {
        // A composite mixes transports; only some report busy ports at all. Those that do not
        // must be skipped rather than suppressing the ones that do.
        IDeviceFinder composite = new AllTransportsDeviceFinder(new IDeviceFinder[]
        {
            new BusyReportingFinder("COM3", null),
            new ListDeviceFinder(Enumerable.Empty<IDeviceInfo>()),                 // reports nothing -- not a reporter
            new BusyReportingFinder("COM7", "usb:2-1"),
        });

        var ports = ((IBusyPortReporter)composite).TakeBusyPortsFromLastPass();

        Assert.Equal(new[] { "COM3", "COM7" }, ports.Select(p => p.PortName).OrderBy(n => n));
    }

    [Fact]
    public void BusyPorts_AggregateThroughANestedComposite()
    {
        // Nesting needs no special handling precisely BECAUSE the composite implements the
        // interface -- the same filter picks up an inner composite and recurses. Pinned so a
        // later "simplification" to a concrete SerialDeviceFinder check would fail here.
        IDeviceFinder inner = new AllTransportsDeviceFinder(
            new IDeviceFinder[] { new BusyReportingFinder("COM9", null) });
        IDeviceFinder outer = new AllTransportsDeviceFinder(
            new IDeviceFinder[] { new ListDeviceFinder(Enumerable.Empty<IDeviceInfo>()), inner });

        var ports = ((IBusyPortReporter)outer).TakeBusyPortsFromLastPass();

        Assert.Equal(new[] { "COM9" }, ports.Select(p => p.PortName));
    }

    /// <summary>Finds nothing, but reports one port as present-and-already-open.</summary>
    private sealed class BusyReportingFinder : IDeviceFinder, IBusyPortReporter
    {
        private readonly BusyPort _busy;

        public BusyReportingFinder(string portName, string? locationKey)
            => _busy = new BusyPort(portName, locationKey);

#pragma warning disable CS0067 // Interface events, unused by this stub.
        public event EventHandler<DeviceDiscoveredEventArgs>? DeviceDiscovered;
        public event EventHandler? DiscoveryCompleted;
#pragma warning restore CS0067

        public Task<IReadOnlyList<IDeviceInfo>> DiscoverAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<IDeviceInfo>>([]);

        public void Dispose()
        {
        }

        // Re-armed by nothing: this stub always reports, which is what makes it a stub. The
        // single-use semantics of the real ledger are pinned in BusyPortLedgerTests.
        IReadOnlyCollection<BusyPort> IBusyPortReporter.TakeBusyPortsFromLastPass() => new[] { _busy };
    }

    #endregion

    /// <summary>Announces a device, listens until its pass is stopped, and then fails.</summary>
    private sealed class BreaksWhenStoppedFinder(IDeviceInfo device) : DeviceFinderBase
    {
        public bool Broke { get; private set; }

        protected override async Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken passToken)
        {
            OnDeviceDiscovered(device);
            await Task.Delay(Timeout.InfiniteTimeSpan, passToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Broke = true;
            throw new ObjectDisposedException("socket");
        }
    }

    /// <summary>Raises its events while its pass runs, as the real finders do.</summary>
    private sealed class LiveDeviceFinder(
        Func<LiveDeviceFinder, CancellationToken, Task<IReadOnlyList<IDeviceInfo>>> pass) : IDeviceFinder
    {
        public static LiveDeviceFinder Finding(params IDeviceInfo[] devices) => new((self, _) =>
        {
            foreach (var device in devices)
            {
                self.Raise(device);
            }

            return Task.FromResult<IReadOnlyList<IDeviceInfo>>(devices);
        });

        public event EventHandler<DeviceDiscoveredEventArgs>? DeviceDiscovered;

#pragma warning disable CS0067 // interface event unused by this fake
        public event EventHandler? DiscoveryCompleted;
#pragma warning restore CS0067

        public bool HasDeviceDiscoveredHandlers => DeviceDiscovered != null;

        public void Raise(IDeviceInfo device) => DeviceDiscovered?.Invoke(this, new DeviceDiscoveredEventArgs(device));

        public Task<IReadOnlyList<IDeviceInfo>> DiscoverAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            => pass(this, cancellationToken);

        public void Dispose()
        {
        }
    }

    private sealed class ListDeviceFinder : IDeviceFinder
    {
        private readonly IReadOnlyList<IDeviceInfo> _devices;
        private readonly Exception? _throw;
        private readonly bool _observeCancellation;

        public ListDeviceFinder(IEnumerable<IDeviceInfo> devices, Exception? throwOnDiscover = null, bool observeCancellation = false)
        {
            _devices = devices.ToList();
            _throw = throwOnDiscover;
            _observeCancellation = observeCancellation;
        }

        public bool Disposed { get; private set; }

        public TimeSpan? LastTimeout { get; private set; }

#pragma warning disable CS0067 // interface events unused by this fake
        public event EventHandler<DeviceDiscoveredEventArgs>? DeviceDiscovered;
        public event EventHandler? DiscoveryCompleted;
#pragma warning restore CS0067

        public Task<IReadOnlyList<IDeviceInfo>> DiscoverAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            LastTimeout = timeout;
            if (_observeCancellation)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (_throw != null)
            {
                throw _throw;
            }

            return Task.FromResult(_devices);
        }

        public void Dispose() => Disposed = true;
    }

    /// <summary>
    /// An exception whose <see cref="object.ToString"/> throws, so an isolation catch cannot
    /// render it into its trace line.
    /// </summary>
    private sealed class UnrenderableException : Exception
    {
        public override string ToString() => throw new InvalidOperationException("cannot render");
    }

    private sealed class FakeDeviceInfo : IDeviceInfo
    {
        public string Name { get; set; } = "Fake";
        public string SerialNumber { get; set; } = "SN";
        public string FirmwareVersion { get; set; } = "3.7.2";
        public IPAddress? IpAddress
        {
            get
            {
                AddressRead?.Invoke();
                return _ipAddress;
            }
            set => _ipAddress = value;
        }

        /// <summary>Runs when the address is read, which is the first thing a WiFi connect does.</summary>
        public Action? AddressRead { get; set; }
        private IPAddress? _ipAddress;

        public string? MacAddress { get; set; }
        public int? Port { get; set; }
        public IPAddress? LocalInterfaceAddress { get; set; }
        public Daqifi.Core.Device.DeviceType Type { get; set; } = Daqifi.Core.Device.DeviceType.Nyquist1;
        public bool IsPowerOn { get; set; } = true;
        public ConnectionType ConnectionType { get; set; } = ConnectionType.Unknown;
        public string? PortName { get; set; }
        public string? DevicePath { get; set; }
        public string? LocationKey { get; set; }
    }

    #endregion
}
