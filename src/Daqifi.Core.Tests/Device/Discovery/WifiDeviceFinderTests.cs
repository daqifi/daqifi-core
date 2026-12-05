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
using Daqifi.Core.Device.Discovery;
using Daqifi.Core.Tests.TestSupport;
using Google.Protobuf;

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

    private static byte[] BuildDiscoveryReply(
        int devicePort, string hostName, string friendlyName = "", string devicePn = "nq1")
    {
        var message = new DaqifiOutMessage
        {
            HostName = hostName,
            DevicePort = (uint)devicePort,
            DeviceSn = 1,
            DevicePn = devicePn,
            FriendlyDeviceName = friendlyName
        };

        using var stream = new MemoryStream();
        message.WriteDelimitedTo(stream);
        return stream.ToArray();
    }
}
