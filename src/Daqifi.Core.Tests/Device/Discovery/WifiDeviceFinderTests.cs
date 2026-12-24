using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;
using Daqifi.Core.Tests.TestSupport;
using Google.Protobuf;
using Microsoft.Extensions.Time.Testing;

namespace Daqifi.Core.Tests.Device.Discovery;

public class WifiDeviceFinderTests
{
    // The part-number to DeviceType mapping this finder uses is covered by
    // DeviceTypeDetectorTests (issue #283).
    [Fact]
    public async Task DiscoverAsync_WithTimeout_CompletesWithinTimeout()
    {
        using var finder = FinderOn(Loopback());
        var timeout = TimeSpan.FromSeconds(2);

        var browse = finder.DiscoverAsync(timeout);

        // Still running after a moment means it is waiting on replies, so what ends it is the timeout.
        var endedOnItsOwn = await Task.WhenAny(browse, Task.Delay(TimeSpan.FromMilliseconds(200))) == browse;
        Assert.False(endedOnItsOwn, "the browse ended before its timeout");

        // Bounds a browse the timeout never ends, not how promptly it ends: the timeout reaches the
        // receive loops through thread-pool hops, which a busy test process can hold for seconds.
        // "Within a second of the timeout" lost that race on CI.
        var devices = await browse.WaitAsync(timeout + TimeSpan.FromSeconds(10));
        Assert.NotNull(devices);
    }

    [Fact]
    public async Task DiscoverAsync_CancelledMidBrowse_ThrowsOperationCanceledException()
    {
        // A timeout ends a browse with what answered by then; a cancellation never does.
        using var finder = FinderOn(Loopback());
        using var cts = new CancellationTokenSource();

        var browse = finder.DiscoverAsync(Timeout.InfiniteTimeSpan, cts.Token);

        // A pass that finds nothing to browse on returns at once. Still running after a moment
        // means it is waiting on replies, so what ends it below is the cancellation.
        var endedOnItsOwn = await Task.WhenAny(browse, Task.Delay(TimeSpan.FromMilliseconds(200))) == browse;
        Assert.False(endedOnItsOwn, "the browse ended before it was cancelled");

        cts.Cancel();

        // Bounded, so a browse that ignored the token fails instead of hanging the run.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => browse.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task DiscoverAsync_AlreadyCancelled_ThrowsOperationCanceledException()
    {
        // Cancelled before the pass starts: it never acquires the discovery lock, so it throws.
        using var finder = new WifiDeviceFinder(0);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => finder.DiscoverAsync(cancellationToken: cts.Token));
    }

    [Fact]
    public async Task DiscoverAsync_RaisesDiscoveryCompletedEvent()
    {
        // Arrange
        using var finder = FinderOn(Loopback());
        var eventRaised = false;
        finder.DiscoveryCompleted += (sender, args) => eventRaised = true;

        // Act
        await finder.DiscoverAsync(TimeSpan.FromMilliseconds(500));

        // Assert
        Assert.True(eventRaised);
    }

    [Fact]
    public async Task DiscoverAsync_AfterDispose_ThrowsObjectDisposedException()
    {
        // Arrange
        var finder = new WifiDeviceFinder();
        finder.Dispose();

        // Act & Assert
        await Assert.ThrowsAsync<ObjectDisposedException>(() => finder.DiscoverAsync());
    }

    // 192.0.2.0/24 is reserved for documentation (RFC 5737), so no host has it to bind to.
    private static WifiDeviceFinder.NetworkInterfaceInfo Unusable() => new()
    {
        LocalAddress = IPAddress.Parse("192.0.2.1"),
        BroadcastEndpoint = new IPEndPoint(IPAddress.Parse("192.0.2.255"), 9)
    };

    // The query goes to a socket nobody reads, so the interface works and nothing replies.
    private static WifiDeviceFinder.NetworkInterfaceInfo Loopback() => new()
    {
        LocalAddress = IPAddress.Loopback,
        BroadcastEndpoint = new IPEndPoint(IPAddress.Loopback, SilentPeerPort)
    };

    // Held for the life of the run: an unbound port would answer with ICMP, which Windows turns
    // into a receive error.
    private static readonly UdpClient SilentPeer = new(new IPEndPoint(IPAddress.Loopback, 0));
    private static int SilentPeerPort => ((IPEndPoint)SilentPeer.Client.LocalEndPoint!).Port;

    private static WifiDeviceFinder FinderOn(params WifiDeviceFinder.NetworkInterfaceInfo[] interfaces)
        => new(0) { InterfaceProvider = () => interfaces };

    [Fact]
    public async Task DiscoverAsync_EveryInterfaceFails_ThrowsAndRaisesCompleted()
    {
        using var finder = FinderOn(Unusable(), Unusable());
        var completed = 0;
        finder.DiscoveryCompleted += (_, _) => completed++;

        await Assert.ThrowsAsync<SocketException>(() => finder.DiscoverAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal(1, completed);
    }

    [Fact]
    public async Task DiscoverAsync_OneInterfaceFails_TheOthersStillListen()
    {
        using var finder = FinderOn(Unusable(), Loopback());

        // Nothing replies, which is a complete and healthy answer.
        Assert.Empty(await finder.DiscoverAsync(TimeSpan.FromMilliseconds(200)));
        Assert.False(((IPartialResultReporter)finder).TakeResultsWerePartialFromLastPass());
    }

    [Fact]
    public async Task DiscoverAsync_NoInterfaces_FindsNothing()
    {
        using var finder = FinderOn();

        Assert.Empty(await finder.DiscoverAsync(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task ContinuousDiscovery_EveryInterfaceFails_ReportsTheErrorAndLosesNothing()
    {
        var inner = FinderOn(Unusable());
        await using var finder = new ContinuousDeviceFinder(inner, new ContinuousDiscoveryOptions
        {
            MissThreshold = 1,
            Interval = TimeSpan.FromMilliseconds(10)
        });
        finder.Reconcile([new DeviceInfo { ConnectionType = ConnectionType.Wifi, MacAddress = "AA:BB" }]);
        var errors = 0;
        finder.ScanError += (_, e) => Interlocked.Increment(ref errors);

        finder.Start();
        await WaitUntil.ThatAsync(
            () => Volatile.Read(ref errors) >= 2, "the failed passes were never reported", TimeSpan.FromSeconds(10));
        await finder.StopAsync();

        Assert.Single(finder.Devices);
    }

    // ---------------------------------------------------------------------
    // Unicast targets (issue #1106): networks that drop broadcast between WiFi clients
    // ---------------------------------------------------------------------

    // Long enough that a busy CI process still gets the query and its reply through.
    private static readonly TimeSpan UnicastPass = TimeSpan.FromSeconds(2);

    private static WifiDeviceFinder UnicastFinder(
        DiscoveryResponder responder, params WifiDeviceFinder.NetworkInterfaceInfo[] interfaces)
        => new(0)
        {
            InterfaceProvider = () => interfaces,
            UnicastPort = responder.EndPoint.Port,
            UnicastTargets = [IPAddress.Loopback],

            // Stands still, so these tests see the first query only.
            TimeProvider = new FakeTimeProvider()
        };

    [Fact]
    public async Task DiscoverAsync_BroadcastDroppedButUnicastTargetAnswers_FindsTheDeviceOnce()
    {
        // The broadcast goes to a socket nobody reads (the network dropped it); the board still
        // answers a query sent to its own address.
        using var responder = new DiscoveryResponder(BuildDiscoveryReply(9760, "DAQiFi-95AC"));
        using var finder = UnicastFinder(responder, Loopback());
        var raised = 0;
        finder.DeviceDiscovered += (_, _) => Interlocked.Increment(ref raised);

        var devices = await finder.DiscoverAsync(UnicastPass);

        var device = Assert.Single(devices);
        Assert.Equal("1", device.SerialNumber);
        Assert.Equal(IPAddress.Loopback, device.IpAddress);
        Assert.Equal(9760, device.Port);
        Assert.Equal(IPAddress.Loopback, device.LocalInterfaceAddress);
        Assert.Equal(ConnectionType.Wifi, device.ConnectionType);
        Assert.Equal(1, Volatile.Read(ref raised));
        Assert.False(((IPartialResultReporter)finder).TakeResultsWerePartialFromLastPass());
    }

    [Fact]
    public async Task DiscoverAsync_DeviceAnswersBroadcastAndUnicast_IsReportedOnce()
    {
        using var responder = new DiscoveryResponder(BuildDiscoveryReply(9760, "DAQiFi-95AC"));
        var broadcastReachesTheBoard = new WifiDeviceFinder.NetworkInterfaceInfo
        {
            LocalAddress = IPAddress.Loopback,
            BroadcastEndpoint = responder.EndPoint
        };
        using var finder = UnicastFinder(responder, broadcastReachesTheBoard);
        var raised = 0;
        finder.DeviceDiscovered += (_, _) => Interlocked.Increment(ref raised);

        var devices = await finder.DiscoverAsync(UnicastPass);

        // Both queries reached the board, so it answered twice; it is one device.
        Assert.Equal(2, responder.Queries);
        Assert.Single(devices);
        Assert.Equal(1, Volatile.Read(ref raised));
    }

    [Fact]
    public async Task DiscoverAsync_NoInterfacesButUnicastTargetAnswers_FindsTheDevice()
    {
        // A routed address (a VPN, another subnet): no interface broadcasts to it, unicast still reaches it.
        using var responder = new DiscoveryResponder(BuildDiscoveryReply(9760, "DAQiFi-95AC"));
        using var finder = UnicastFinder(responder);

        var device = Assert.Single(await finder.DiscoverAsync(UnicastPass));

        Assert.Equal(IPAddress.Loopback, device.IpAddress);
        Assert.False(((IPartialResultReporter)finder).TakeResultsWerePartialFromLastPass());
    }

    [Fact]
    public async Task DiscoverAsync_UnicastTargetRefuses_IsNotAnErrorAndTheBroadcastStillListens()
    {
        // Nothing listens on the port, so the target answers with an ICMP error, which a connected
        // socket reports as a receive error. A stale address of a recent device does that every pass.
        using var finder = new WifiDeviceFinder(0)
        {
            InterfaceProvider = () => [Loopback()],
            UnicastPort = ClosedLoopbackPort(),
            UnicastTargets = [IPAddress.Loopback]
        };
        var browse = finder.DiscoverAsync(TimeSpan.FromMilliseconds(500));

        // The broadcast socket keeps the pass open to its timeout.
        var endedOnItsOwn = await Task.WhenAny(browse, Task.Delay(TimeSpan.FromMilliseconds(200))) == browse;
        Assert.False(endedOnItsOwn, "the pass ended before its timeout");

        Assert.Empty(await browse.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(((IPartialResultReporter)finder).TakeResultsWerePartialFromLastPass());
    }

    [Fact]
    public async Task DiscoverAsync_OnlyUnicastTargetRefuses_FindsNothingWithoutError()
    {
        using var finder = new WifiDeviceFinder(0)
        {
            InterfaceProvider = () => [],
            UnicastPort = ClosedLoopbackPort(),
            UnicastTargets = [IPAddress.Loopback]
        };

        Assert.Empty(await finder.DiscoverAsync(TimeSpan.FromMilliseconds(500)).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(((IPartialResultReporter)finder).TakeResultsWerePartialFromLastPass());
    }

    [Fact]
    public async Task DiscoverAsync_EveryInterfaceFailsButUnicastTargetAnswers_ReturnsItAsPartial()
    {
        // The broadcast failed as a whole, so what unicast found is only part of the answer.
        using var responder = new DiscoveryResponder(BuildDiscoveryReply(9760, "DAQiFi-95AC"));
        using var finder = UnicastFinder(responder, Unusable());

        Assert.Single(await finder.DiscoverAsync(UnicastPass));
        Assert.True(((IPartialResultReporter)finder).TakeResultsWerePartialFromLastPass());
    }

    [Fact]
    public async Task DiscoverAsync_EveryInterfaceFailsAndUnicastTargetIsSilent_Throws()
    {
        // The broadcast failed and nothing answered, so an empty list would read as "nothing is there".
        using var finder = new WifiDeviceFinder(0)
        {
            InterfaceProvider = () => [Unusable()],
            UnicastPort = SilentPeerPort,
            UnicastTargets = [IPAddress.Loopback]
        };

        await Assert.ThrowsAsync<SocketException>(() => finder.DiscoverAsync(TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public async Task DiscoverAsync_CancelledDuringInterfaceLookup_SendsNoUnicastQuery()
    {
        using var responder = new DiscoveryResponder(BuildDiscoveryReply(9760, "DAQiFi-95AC"));
        using var cts = new CancellationTokenSource();
        using var finder = new WifiDeviceFinder(0)
        {
            InterfaceProvider = () =>
            {
                cts.Cancel();
                return [];
            },
            UnicastPort = responder.EndPoint.Port,
            UnicastTargets = [IPAddress.Loopback]
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => finder.DiscoverAsync(TimeSpan.FromSeconds(30), cts.Token));

        // A query sent on loopback arrives within this window; none was sent.
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        Assert.Equal(0, responder.Queries);
    }

    [Fact]
    public async Task DiscoverAsync_DeadlinePassesDuringInterfaceLookup_SendsNoQueryAndReportsPartial()
    {
        // A board that was given no time to reply must not read as a board that is gone, or
        // continuous discovery counts the pass as a miss.
        using var responder = new DiscoveryResponder(BuildDiscoveryReply(9760, "DAQiFi-95AC"));
        using var finder = new WifiDeviceFinder(0)
        {
            InterfaceProvider = () =>
            {
                Thread.Sleep(TimeSpan.FromSeconds(1)); // well past the 25 ms deadline, even on a busy CI box
                return [];
            },
            UnicastPort = responder.EndPoint.Port,
            UnicastTargets = [IPAddress.Loopback]
        };

        Assert.Empty(await finder.DiscoverAsync(TimeSpan.FromMilliseconds(25)));
        Assert.True(((IPartialResultReporter)finder).TakeResultsWerePartialFromLastPass());

        await Task.Delay(TimeSpan.FromMilliseconds(300));
        Assert.Equal(0, responder.Queries);
    }

    // The broadcast path (issue #1132) ends the same way as the unicast path above.
    private static WifiDeviceFinder.NetworkInterfaceInfo BroadcastTo(DiscoveryResponder responder) => new()
    {
        LocalAddress = IPAddress.Loopback,
        BroadcastEndpoint = responder.EndPoint
    };

    [Fact]
    public async Task DiscoverAsync_DeadlinePassesDuringInterfaceLookup_SendsNoBroadcastAndReportsPartial()
    {
        using var responder = new DiscoveryResponder(BuildDiscoveryReply(9760, "DAQiFi-95AC"));
        using var finder = new WifiDeviceFinder(0)
        {
            InterfaceProvider = () =>
            {
                Thread.Sleep(TimeSpan.FromSeconds(1)); // well past the 25 ms deadline, even on a busy CI box
                return [BroadcastTo(responder)];
            }
        };

        Assert.Empty(await finder.DiscoverAsync(TimeSpan.FromMilliseconds(25)));
        Assert.True(((IPartialResultReporter)finder).TakeResultsWerePartialFromLastPass());

        // A query sent on loopback arrives within this window; none was sent.
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        Assert.Equal(0, responder.Queries);
    }

    [Fact]
    public async Task DiscoverAsync_CancelledDuringInterfaceLookup_SendsNoBroadcast()
    {
        using var responder = new DiscoveryResponder(BuildDiscoveryReply(9760, "DAQiFi-95AC"));
        using var cts = new CancellationTokenSource();
        using var finder = new WifiDeviceFinder(0)
        {
            InterfaceProvider = () =>
            {
                cts.Cancel();
                return [BroadcastTo(responder)];
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => finder.DiscoverAsync(TimeSpan.FromSeconds(30), cts.Token));

        await Task.Delay(TimeSpan.FromMilliseconds(300));
        Assert.Equal(0, responder.Queries);
    }

    [Fact]
    public async Task DiscoverAsync_DeadlinePassesDuringAnEmptyInterfaceLookup_ReportsPartial()
    {
        using var finder = new WifiDeviceFinder(0)
        {
            InterfaceProvider = () =>
            {
                Thread.Sleep(TimeSpan.FromSeconds(1)); // well past the 25 ms deadline
                return [];
            }
        };

        Assert.Empty(await finder.DiscoverAsync(TimeSpan.FromMilliseconds(25)));
        Assert.True(((IPartialResultReporter)finder).TakeResultsWerePartialFromLastPass());
    }

    [Fact]
    public async Task ContinuousDiscovery_EveryLookupOutlivesItsPassAndFindsNoInterface_LosesNothing()
    {
        // An adapter change can make the lookup both slow and empty. A pass that ran out of time
        // there gave the board no chance to answer, so it is not a miss.
        var lookups = 0;
        var inner = new WifiDeviceFinder(0)
        {
            InterfaceProvider = () =>
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(250));
                Interlocked.Increment(ref lookups);
                return [];
            }
        };
        await using var finder = new ContinuousDeviceFinder(inner, new ContinuousDiscoveryOptions
        {
            MissThreshold = 1,
            Interval = TimeSpan.FromMilliseconds(10),
            PassTimeout = TimeSpan.FromMilliseconds(40)
        });
        finder.Reconcile([new DeviceInfo { ConnectionType = ConnectionType.Wifi, MacAddress = "AA:BB" }]);
        var lost = 0;
        finder.DeviceLost += (_, _) => Interlocked.Increment(ref lost);

        finder.Start();
        await WaitUntil.ThatAsync(
            () => Volatile.Read(ref lookups) >= 3, "the passes never ran", TimeSpan.FromSeconds(10));
        await finder.StopAsync();

        Assert.Equal(0, Volatile.Read(ref lost));
        Assert.Single(finder.Devices);
    }

    [Fact]
    public async Task ContinuousDiscovery_TimelyLookupFindsNoInterface_IsAMiss()
    {
        // The control for the test above: a pass that had its time and found no interface is a
        // complete, empty answer.
        var inner = new WifiDeviceFinder(0) { InterfaceProvider = () => [] };
        await using var finder = new ContinuousDeviceFinder(inner, new ContinuousDiscoveryOptions
        {
            MissThreshold = 1,
            Interval = TimeSpan.FromMilliseconds(10),
            PassTimeout = TimeSpan.FromSeconds(5)
        });
        finder.Reconcile([new DeviceInfo { ConnectionType = ConnectionType.Wifi, MacAddress = "AA:BB" }]);
        var lost = 0;
        finder.DeviceLost += (_, _) => Interlocked.Increment(ref lost);

        finder.Start();
        await WaitUntil.ThatAsync(
            () => Volatile.Read(ref lost) >= 1, "the board was never lost", TimeSpan.FromSeconds(10));
        await finder.StopAsync();

        Assert.Empty(finder.Devices);
    }

    [Fact]
    public void UnicastTargets_DefaultsToEmpty()
    {
        using var finder = new WifiDeviceFinder();

        Assert.Empty(finder.UnicastTargets);
    }

    [Fact]
    public void UnicastTargets_SetNull_ThrowsArgumentNullException()
    {
        using var finder = new WifiDeviceFinder();

        var ex = Assert.Throws<ArgumentNullException>(() => finder.UnicastTargets = null!);
        Assert.Equal("value", ex.ParamName);
    }

    [Fact]
    public void UnicastTargets_SetWithNullAddress_ThrowsArgumentExceptionAndKeepsTheOldList()
    {
        using var finder = new WifiDeviceFinder { UnicastTargets = [IPAddress.Loopback] };

        var ex = Assert.Throws<ArgumentException>(() => finder.UnicastTargets = [IPAddress.Loopback, null!]);
        Assert.Equal("value", ex.ParamName);
        Assert.Equal([IPAddress.Loopback], finder.UnicastTargets);
    }

    [Fact]
    public void UnicastTargets_Set_CopiesTheListAndDropsRepeats()
    {
        var targets = new List<IPAddress> { IPAddress.Parse("192.168.1.30"), IPAddress.Parse("192.168.1.30") };
        using var finder = new WifiDeviceFinder { UnicastTargets = targets };

        // A later change to the caller's list does not reach the finder.
        targets.Add(IPAddress.Parse("10.0.0.2"));

        Assert.Equal([IPAddress.Parse("192.168.1.30")], finder.UnicastTargets);
    }

    // ---------------------------------------------------------------------
    // Repeated queries (issue #1264): UDP loses packets
    // ---------------------------------------------------------------------

    private static WifiDeviceFinder RepeatingFinder(DiscoveryResponder responder, bool unicast, TimeProvider clock)
        => new(0)
        {
            InterfaceProvider = () => unicast ? [] : [BroadcastTo(responder)],
            UnicastPort = responder.EndPoint.Port,
            UnicastTargets = unicast ? [IPAddress.Loopback] : [],
            TimeProvider = clock
        };

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task DiscoverAsync_FirstQueriesAreLost_ARepeatFindsTheDevice(bool unicast, int lost)
    {
        var clock = new FakeTimeProvider();
        using var responder = new DiscoveryResponder(BuildDiscoveryReply(9760, "DAQiFi-95AC"), lost);
        using var finder = RepeatingFinder(responder, unicast, clock);
        using var cts = new CancellationTokenSource();
        var found = new TaskCompletionSource<IDeviceInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        finder.DeviceDiscovered += (_, e) => found.TrySetResult(e.DeviceInfo);

        var browse = finder.DiscoverAsync(Timeout.InfiniteTimeSpan, cts.Token);
        await FakeClockPump.UntilAsync(
            clock, found.Task, TimeSpan.FromMilliseconds(250), "the board was never found after a lost query");

        Assert.Equal("1", (await found.Task).SerialNumber);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => browse.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscoverAsync_LongPass_AsksThreeTimesAndReportsTheDeviceOnce(bool unicast)
    {
        var clock = new FakeTimeProvider();
        using var responder = new DiscoveryResponder(BuildDiscoveryReply(9760, "DAQiFi-95AC"));
        using var finder = RepeatingFinder(responder, unicast, clock);
        using var cts = new CancellationTokenSource();
        var raised = 0;
        finder.DeviceDiscovered += (_, _) => Interlocked.Increment(ref raised);

        var browse = finder.DiscoverAsync(Timeout.InfiniteTimeSpan, cts.Token);
        await FakeClockPump.ForAsync(clock, TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(500));
        await WaitUntil.ThatAsync(() => responder.Queries >= 3, () => $"{responder.Queries} queries arrived, not 3");
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => browse.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(3, await responder.QueriesSoFarAsync());
        Assert.Equal(1, Volatile.Read(ref raised));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DiscoverAsync_PassEndsBeforeTheRepeat_SendsNoMoreQueries(bool unicast, bool cancel)
    {
        var clock = new FakeTimeProvider();
        using var responder = new DiscoveryResponder(BuildDiscoveryReply(9760, "DAQiFi-95AC"));
        using var finder = RepeatingFinder(responder, unicast, clock);
        using var cts = new CancellationTokenSource();

        var browse = finder.DiscoverAsync(cancel ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(500), cts.Token);
        await WaitUntil.ThatAsync(() => responder.Queries == 1, "the first query never arrived");
        if (cancel)
        {
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => browse.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        else
        {
            await browse.WaitAsync(TimeSpan.FromSeconds(10));
        }

        clock.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal(1, await responder.QueriesSoFarAsync());
    }

    [Fact]
    public async Task DiscoverAsync_RepeatsFail_TheSocketStillListens()
    {
        var clock = new FakeTimeProvider();
        using var board = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var destination = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)board.Client.LocalEndPoint!).Port);
        using var finder = new WifiDeviceFinder(0)
        {
            InterfaceProvider = () => [new() { LocalAddress = IPAddress.Loopback, BroadcastEndpoint = destination }],
            TimeProvider = clock
        };

        var browse = finder.DiscoverAsync(UnicastPass);
        var query = await board.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10));

        // The finder's IPv4 socket cannot send to an IPv6 address, so each repeat throws.
        destination.Address = IPAddress.IPv6Loopback;
        await FakeClockPump.ForAsync(clock, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(500));

        // The board's answer to the first query is only now on its way.
        await board.SendAsync(BuildDiscoveryReply(9760, "DAQiFi-95AC"), query.RemoteEndPoint);

        Assert.Single(await browse.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(((IPartialResultReporter)finder).TakeResultsWerePartialFromLastPass());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscoverAndConnectAsync_WifiFinderStoppedAtTheFirstReply_Connects(bool unicast)
    {
        // The stop closes sockets that are still listening, which must not read as a failed discovery.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var responder = new DiscoveryResponder(
            BuildDiscoveryReply(((IPEndPoint)listener.LocalEndpoint).Port, "DAQiFi-95AC"));
        using var finder = RepeatingFinder(responder, unicast, new FakeTimeProvider());

        await using var device = await DaqifiDeviceFactory.DiscoverAndConnectAsync(
            timeout: Timeout.InfiniteTimeSpan,
            options: new DeviceConnectionOptions { InitializeDevice = false },
            finder: finder).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("DAQiFi-95AC", device.Name);
    }

    private static int ClosedLoopbackPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    /// <summary>
    /// A board on loopback that answers every discovery query with <c>reply</c>, except the first
    /// <c>lost</c> ones, from its own thread so a busy thread pool cannot hold its answer back.
    /// </summary>
    private sealed class DiscoveryResponder : IDisposable
    {
        private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly Thread _thread;
        private readonly TaskCompletionSource<int> _marker = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _queries;
        private volatile bool _stopping;

        public DiscoveryResponder(byte[] reply, int lost = 0)
        {
            _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));

            // Disposing a socket that a thread is blocked receiving on can wait for that receive
            // forever on macOS, so the thread wakes up regularly to see whether it should stop.
            _socket.ReceiveTimeout = 100;
            _thread = new Thread(() => Answer(reply, lost)) { IsBackground = true };
            _thread.Start();
        }

        public IPEndPoint EndPoint => (IPEndPoint)_socket.LocalEndPoint!;

        public int Queries => Volatile.Read(ref _queries);

        /// <summary>
        /// The number of queries that were sent before this call: an empty datagram queues behind
        /// them, so nothing has to wait for a query that may never come.
        /// </summary>
        /// <remarks>
        /// The empty datagram is sent again until it is seen, because a datagram can be lost. On
        /// Windows a receive that ends by its timeout, which happens here every 100 ms, can take one
        /// with it. The first one that arrives gives the answer.
        /// </remarks>
        public async Task<int> QueriesSoFarAsync()
        {
            using var sender = new UdpClient(AddressFamily.InterNetwork);
            for (var attempt = 0; attempt < 20 && !_marker.Task.IsCompleted; attempt++)
            {
                await sender.SendAsync(Array.Empty<byte>(), EndPoint);
                await Task.WhenAny(_marker.Task, Task.Delay(TimeSpan.FromMilliseconds(500)));
            }

            return await _marker.Task.WaitAsync(TimeSpan.Zero);
        }

        private void Answer(byte[] reply, int lost)
        {
            var buffer = new byte[1024];
            while (!_stopping)
            {
                try
                {
                    EndPoint sender = new IPEndPoint(IPAddress.Any, 0);
                    if (_socket.ReceiveFrom(buffer, ref sender) == 0)
                    {
                        _marker.TrySetResult(_queries);
                        continue;
                    }

                    if (Interlocked.Increment(ref _queries) > lost)
                    {
                        _socket.SendTo(reply, sender);
                    }
                }
                catch (SocketException)
                {
                    // The receive timed out, or (on Windows) an earlier reply's ICMP error surfaced
                    // here. Either way, keep answering until told to stop.
                }
            }
        }

        public void Dispose()
        {
            _stopping = true;
            _thread.Join();
            _socket.Dispose();
        }
    }

    // Virtual / tunnel adapter filter — issue #179.
    // WSL2 mirrored networking, Hyper-V vEthernet, VPN/TAP adapters frequently share a /24
    // subnet with the real WiFi/Ethernet NIC and cause Windows routing to pick the wrong egress
    // for broadcasts, silently breaking discovery.
    [Theory]
    [InlineData("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter")]
    [InlineData("vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter")]
    [InlineData("Ethernet 3", "Hyper-V Virtual Ethernet Adapter #2")]
    [InlineData("Ethernet 4", "WSL Virtual Ethernet Adapter")]
    [InlineData("VirtualBox Host-Only Network", "VirtualBox Host-Only Ethernet Adapter")]
    [InlineData("VMware Network Adapter VMnet1", "VMware Virtual Ethernet Adapter for VMnet1")]
    [InlineData("OpenVPN TAP-Windows6", "TAP-Windows Adapter V9")]
    // Keyword present only in name (not description) — both fields must be checked.
    [InlineData("vEthernet (Default Switch)", "")]
    [InlineData("WSL Bridge", "Generic Adapter")]
    [InlineData("VMware NAT", "Generic Adapter")]
    public void IsVirtualOrTunnelInterface_VirtualAdapters_ReturnsTrue(string name, string description)
    {
        Assert.True(WifiDeviceFinder.IsVirtualOrTunnelInterface(name, description));
    }

    [Theory]
    [InlineData("Wi-Fi", "Intel(R) Wi-Fi 6 AX201 160MHz")]
    [InlineData("Ethernet", "Realtek PCIe GbE Family Controller")]
    [InlineData("Ethernet 2", "Intel(R) Ethernet Connection I219-LM")]
    [InlineData("WLAN", "Qualcomm Atheros QCA9377 Wireless Network Adapter")]
    public void IsVirtualOrTunnelInterface_PhysicalAdapters_ReturnsFalse(string name, string description)
    {
        Assert.False(WifiDeviceFinder.IsVirtualOrTunnelInterface(name, description));
    }

    [Fact]
    public void IsVirtualOrTunnelInterface_NullInputs_ReturnsFalse()
    {
        Assert.False(WifiDeviceFinder.IsVirtualOrTunnelInterface(null, null));
    }

    // Mixed-NIC selection — issue #179.
    // Simulates the realistic Windows multi-NIC scenario: physical WiFi + physical Ethernet +
    // WSL2 vEthernet + Hyper-V vEthernet + a down NIC + a non-IPv4 NIC + an unsupported
    // interface type. The filter must keep only the eligible physical adapters.
    [Fact]
    public void ShouldIncludeInterface_MixedNicList_ExcludesVirtualAndIneligible()
    {
        var nics = new (string Name, string Description, OperationalStatus Status, NetworkInterfaceType Type, bool IPv4, bool Expected)[]
        {
            ("Wi-Fi", "Intel(R) Wi-Fi 6 AX201", OperationalStatus.Up, NetworkInterfaceType.Wireless80211, true, true),
            ("Ethernet", "Realtek PCIe GbE", OperationalStatus.Up, NetworkInterfaceType.Ethernet, true, true),
            ("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", OperationalStatus.Up, NetworkInterfaceType.Ethernet, true, false),
            ("vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter", OperationalStatus.Up, NetworkInterfaceType.Ethernet, true, false),
            ("VirtualBox Host-Only", "VirtualBox Host-Only Ethernet Adapter", OperationalStatus.Up, NetworkInterfaceType.Ethernet, true, false),
            ("Ethernet 2", "Disconnected adapter", OperationalStatus.Down, NetworkInterfaceType.Ethernet, true, false),
            ("Loopback", "Software Loopback", OperationalStatus.Up, NetworkInterfaceType.Loopback, true, false),
            ("Tunnel", "Teredo Tunneling", OperationalStatus.Up, NetworkInterfaceType.Tunnel, true, false),
            ("Ethernet 3", "Some IPv6-only adapter", OperationalStatus.Up, NetworkInterfaceType.Ethernet, false, false),
        };

        var included = nics
            .Where(n => WifiDeviceFinder.ShouldIncludeInterface(n.Name, n.Description, n.Status, n.Type, n.IPv4))
            .Select(n => n.Name)
            .ToList();

        Assert.Equal(new[] { "Wi-Fi", "Ethernet" }, included);

        foreach (var nic in nics)
        {
            var actual = WifiDeviceFinder.ShouldIncludeInterface(nic.Name, nic.Description, nic.Status, nic.Type, nic.IPv4);
            Assert.True(actual == nic.Expected, $"NIC '{nic.Name}' expected {nic.Expected} but got {actual}");
        }
    }

    // The exclusions above must not rest on the interface type alone. Each row here is
    // excluded for a reason the type does not carry — not Up, loopback, no IPv4, a virtual
    // adapter name — and stays excluded even when the platform reports the type as Unknown.
    [Theory]
    // Down, and otherwise a perfectly good WiFi adapter.
    [InlineData("Wi-Fi", "Intel(R) Wi-Fi 6 AX201", OperationalStatus.Down, NetworkInterfaceType.Wireless80211, true)]
    [InlineData("wlan0", "wlan0", OperationalStatus.Down, NetworkInterfaceType.Unknown, true)]
    [InlineData("eth0", "eth0", OperationalStatus.Dormant, NetworkInterfaceType.Unknown, true)]
    // Loopback: Up, IPv4-capable, and never a broadcast target.
    [InlineData("Loopback Pseudo-Interface 1", "Software Loopback Interface 1", OperationalStatus.Up, NetworkInterfaceType.Loopback, true)]
    [InlineData("lo", "lo", OperationalStatus.Up, NetworkInterfaceType.Loopback, true)]
    // Tunnel adapters.
    [InlineData("Teredo Tunneling Pseudo-Interface", "Teredo Tunneling Pseudo-Interface", OperationalStatus.Up, NetworkInterfaceType.Tunnel, true)]
    // No IPv4 support.
    [InlineData("Ethernet 3", "Some IPv6-only adapter", OperationalStatus.Up, NetworkInterfaceType.Ethernet, false)]
    [InlineData("dummy0", "dummy0", OperationalStatus.Up, NetworkInterfaceType.Unknown, false)]
    // Virtual adapters, caught by name or description whatever the type says.
    [InlineData("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", OperationalStatus.Up, NetworkInterfaceType.Ethernet, true)]
    [InlineData("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", OperationalStatus.Up, NetworkInterfaceType.Unknown, true)]
    [InlineData("VirtualBox Host-Only Network", "VirtualBox Host-Only Ethernet Adapter", OperationalStatus.Up, NetworkInterfaceType.Unknown, true)]
    [InlineData("VMware Network Adapter VMnet1", "VMware Virtual Ethernet Adapter for VMnet1", OperationalStatus.Up, NetworkInterfaceType.Unknown, true)]
    [InlineData("OpenVPN TAP-Windows6", "TAP-Windows Adapter V9", OperationalStatus.Up, NetworkInterfaceType.Unknown, true)]
    public void ShouldIncludeInterface_IneligibleNic_IsExcludedRegardlessOfType(
        string name,
        string description,
        OperationalStatus status,
        NetworkInterfaceType type,
        bool supportsIPv4)
    {
        Assert.False(WifiDeviceFinder.ShouldIncludeInterface(name, description, status, type, supportsIPv4));
    }

    // Android interface filter — issue #846.
    // .NET for Android reports the phone's real WiFi adapter as NetworkInterfaceType.Unknown,
    // because the type is inferred from the hardware type and wlan0 is ARPHRD_ETHER. The type
    // was the only thing that excluded it, so no interface on the phone passed the filter,
    // GetAllNetworkInterfaces returned an empty list, and WiFi discovery found nothing.
    [Theory]
    [InlineData("wlan0", "wlan0")]
    [InlineData("eth0", "eth0")]
    [InlineData("rmnet0", "rmnet0")]
    public void ShouldIncludeInterface_UpIPv4CapableUnknownType_IsIncluded(string name, string description)
    {
        Assert.True(WifiDeviceFinder.ShouldIncludeInterface(
            name,
            description,
            OperationalStatus.Up,
            NetworkInterfaceType.Unknown,
            supportsIPv4: true));
    }

    // The interface list a Galaxy A16 5G on Android 15 (API 35) reported under net10.0-android,
    // measured on issue #846. Only wlan0 carries a usable unicast IPv4 address, so only wlan0
    // is a broadcast target: dummy0 supports no IPv4 and lo is loopback.
    [Fact]
    public void ShouldIncludeInterface_AndroidNicList_KeepsOnlyWlan0()
    {
        var nics = new (string Name, string Description, OperationalStatus Status, NetworkInterfaceType Type, bool IPv4, bool Expected)[]
        {
            ("wlan0", "wlan0", OperationalStatus.Up, NetworkInterfaceType.Unknown, true, true),
            ("dummy0", "dummy0", OperationalStatus.Up, NetworkInterfaceType.Unknown, false, false),
            ("lo", "lo", OperationalStatus.Up, NetworkInterfaceType.Loopback, true, false),
        };

        var included = nics
            .Where(n => WifiDeviceFinder.ShouldIncludeInterface(n.Name, n.Description, n.Status, n.Type, n.IPv4))
            .Select(n => n.Name)
            .ToList();

        Assert.Equal(new[] { "wlan0" }, included);

        foreach (var nic in nics)
        {
            var actual = WifiDeviceFinder.ShouldIncludeInterface(nic.Name, nic.Description, nic.Status, nic.Type, nic.IPv4);
            Assert.True(actual == nic.Expected, $"NIC '{nic.Name}' expected {nic.Expected} but got {actual}");
        }
    }

    // ---------------------------------------------------------------------
    // TCP data-port resolution (daqifi-core#244)
    // ---------------------------------------------------------------------

    [Fact]
    public void DefaultTcpDataPort_IsFirmwareDefault()
    {
        Assert.Equal(9760, Daqifi.Core.Device.DaqifiDeviceFactory.DefaultTcpDataPort);
    }

    [Fact]
    public async Task ProbeTcpDataPortAsync_WithNullHost_Throws()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => WifiDeviceFinder.ProbeTcpDataPortAsync(null!, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task ProbeTcpDataPortAsync_WithNonPositiveTimeout_Throws()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => WifiDeviceFinder.ProbeTcpDataPortAsync(IPAddress.Loopback, TimeSpan.Zero));
    }

    [Fact]
    public async Task ProbeTcpDataPortAsync_WithOutOfRangeDiscoveryPort_Throws()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => WifiDeviceFinder.ProbeTcpDataPortAsync(IPAddress.Loopback, 70000, TimeSpan.FromSeconds(1)));
    }

    // The probe now binds the local socket to the discovery port itself (so it catches firmware that
    // replies to the well-known port). A test responder therefore occupies that port on IPAddress.Any,
    // which deterministically forces the probe's own bind to fail over to an ephemeral local port —
    // and the responder then replies to the probe's source endpoint, modelling firmware that answers
    // to the sender's port. Binding the responder on Any (not Loopback) guarantees the bind conflict.
    [Fact]
    public async Task ProbeTcpDataPortAsync_WhenHostAnswers_ReturnsAdvertisedDataPort()
    {
        const int advertisedPort = 12345;

        using var responder = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        var discoveryPort = ((IPEndPoint)responder.Client.LocalEndPoint!).Port;
        using var responderDone = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var replyBytes = BuildDiscoveryReply(devicePort: advertisedPort, hostName: "ProbeTestDevice");
        var responderTask = Task.Run(async () =>
        {
            var query = await responder.ReceiveAsync(responderDone.Token);
            await responder.SendAsync(replyBytes, replyBytes.Length, query.RemoteEndPoint);
        });

        var resolved = await WifiDeviceFinder.ProbeTcpDataPortAsync(
            IPAddress.Loopback, discoveryPort, TimeSpan.FromSeconds(3));

        await responderTask;
        Assert.Equal(advertisedPort, resolved);
    }

    [Fact]
    public async Task ProbeTcpDataPortAsync_WhenHostAdvertisesOutOfRangePort_ReturnsNull()
    {
        // A device reporting a DevicePort outside the valid 1..65535 TCP range is not a usable port;
        // the probe must not hand it back (which would defeat the caller's default-port fallback).
        using var responder = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        var discoveryPort = ((IPEndPoint)responder.Client.LocalEndPoint!).Port;
        using var responderDone = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var replyBytes = BuildDiscoveryReply(devicePort: 70000, hostName: "BadPortDevice");
        var responderTask = Task.Run(async () =>
        {
            var query = await responder.ReceiveAsync(responderDone.Token);
            await responder.SendAsync(replyBytes, replyBytes.Length, query.RemoteEndPoint);
        });

        var resolved = await WifiDeviceFinder.ProbeTcpDataPortAsync(
            IPAddress.Loopback, discoveryPort, TimeSpan.FromMilliseconds(600));

        try { await responderTask; } catch (OperationCanceledException) { /* responder may outlive the probe */ }
        responderDone.Cancel();
        Assert.Null(resolved);
    }

    [Fact]
    public async Task ProbeTcpDataPortAsync_WhenNoHostAnswers_ReturnsNull()
    {
        // Bind (but never read from) a socket so the port is occupied yet silent — nothing answers
        // the query, so the probe should time out and return null rather than throw.
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        var discoveryPort = ((IPEndPoint)silent.Client.LocalEndPoint!).Port;

        var resolved = await WifiDeviceFinder.ProbeTcpDataPortAsync(
            IPAddress.Loopback, discoveryPort, TimeSpan.FromMilliseconds(500));

        Assert.Null(resolved);
    }

    [Fact]
    public async Task ProbeTcpDataPortAsync_WhenCallerCancels_ThrowsOperationCanceled()
    {
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        var discoveryPort = ((IPEndPoint)silent.Client.LocalEndPoint!).Port;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => WifiDeviceFinder.ProbeTcpDataPortAsync(
                IPAddress.Loopback, discoveryPort, TimeSpan.FromSeconds(5), cts.Token));
    }

    [Fact]
    public void ParseDeviceInfo_WithFriendlyName_ReportsFriendlyNamePartNumberAndHostName()
    {
        // Issue #1092: the discovery reply carries friendly_device_name; discovery must not drop
        // it. Name stays the host name for compatibility.
        var reply = BuildDiscoveryReply(9760, "DAQiFi-95AC", friendlyName: "Bench rig");

        var device = WifiDeviceFinder.ParseDeviceInfo(reply, new IPEndPoint(IPAddress.Loopback, 30303), null);

        Assert.NotNull(device);
        Assert.Equal("Bench rig", device.FriendlyName);
        Assert.Equal("nq1", device.PartNumber);
        Assert.Equal("DAQiFi-95AC", device.HostName);
        Assert.Equal("DAQiFi-95AC", device.Name);
    }

    [Fact]
    public void ParseDeviceInfo_WithoutFriendlyName_LeavesFriendlyNameNull()
    {
        var reply = BuildDiscoveryReply(9760, "", devicePn: "");

        var device = WifiDeviceFinder.ParseDeviceInfo(reply, new IPEndPoint(IPAddress.Loopback, 30303), null);

        Assert.NotNull(device);
        Assert.Null(device.FriendlyName);
        Assert.Null(device.PartNumber);
        Assert.Null(device.HostName);
    }

    [Theory]
    [InlineData(0u, false)] // STANDBY
    [InlineData(1u, true)]  // POWERED_UP
    [InlineData(2u, true)]  // POWERED_UP_EXT_DOWN: on, with the external power off for a low battery
    public void ParseDeviceInfo_ReportsWhetherTheBoardIsOn(uint powerStatus, bool expected)
    {
        var reply = BuildDiscoveryReply(9760, "DAQiFi-95AC", powerStatus: powerStatus);

        var device = WifiDeviceFinder.ParseDeviceInfo(reply, new IPEndPoint(IPAddress.Loopback, 30303), null);

        Assert.NotNull(device);
        Assert.Equal(expected, device.IsPowerOn);
    }

    private static byte[] BuildDiscoveryReply(
        int devicePort, string hostName, string friendlyName = "", string devicePn = "nq1", uint powerStatus = 0)
    {
        var message = new DaqifiOutMessage
        {
            HostName = hostName,
            DevicePort = (uint)devicePort,
            DeviceSn = 1,
            DevicePn = devicePn,
            FriendlyDeviceName = friendlyName,
            PwrStatus = powerStatus
        };

        using var stream = new MemoryStream();
        message.WriteDelimitedTo(stream);
        return stream.ToArray();
    }
}
