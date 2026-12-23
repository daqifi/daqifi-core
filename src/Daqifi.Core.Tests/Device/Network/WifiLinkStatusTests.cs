using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Network;
using Daqifi.Core.Firmware;
using Xunit;

namespace Daqifi.Core.Tests.Device.Network;

/// <summary>
/// Covers <see cref="IWifiLinkStatusProvider"/> on <see cref="DaqifiStreamingDevice"/> (#955): the
/// firmware v3.9.0 live WiFi queries <c>LAN:CONnected?</c> and <c>LAN:NETType? 1</c>, their reply
/// parsing, the standby/disabled <c>-200</c> answer, and the v3.9.0 feature gate.
/// </summary>
/// <remarks>
/// Reply shapes are the firmware's at tag v3.9.0 (<c>SCPI_LANConnectedGet</c> /
/// <c>SCPI_LANNetModeGet</c> in <c>SCPILAN.c</c>): a bare mnemonic or a bare integer, and SCPI
/// errors queued and, on today's firmware, volunteered inline as <c>**ERROR: code, "text"</c>.
/// Since #1162 each query drains the error queue and reads its verdict with <c>SYSTem:ERRor?</c>,
/// so refusals are covered both with the volunteered line and from the queue alone.
/// </remarks>
public class WifiLinkStatusTests
{
    private static readonly string ConnectedQuery = ScpiMessageProducer.GetLanConnected.Data;
    private static readonly string ActiveModeQuery = ScpiMessageProducer.GetLanActiveWifiMode.Data;
    private static readonly string AddressQuery = ScpiMessageProducer.GetLanAddress.Data;

    private static readonly string ErrorQueueQuery = ScpiMessageProducer.GetSystemError.Data;

    /// <summary>A command another caller sends that the device rejects, queuing <see cref="CompetingCallersError"/>.</summary>
    private const string CompetingBadCommand = "SYSTem:BOGUSquery?";
    private const string CompetingCallersError = "-113,\"Undefined header\"";

    /// <summary>What <c>SYSTem:ERRor?</c> returned for the standby -200 on the bench.</summary>
    private const string StandbyQueueEntry = "-200,\"Execution error\"";

    /// <summary>
    /// What the bench Nq1 on firmware 3.9.0 volunteered for <c>CONnected?</c> in standby: the
    /// generic -200 text, not the custom message <c>SCPI_LANConnectedGet</c> passes.
    /// </summary>
    private const string WifiNotReadyOnTheWire = "**ERROR: -200, \"Execution error\"";

    #region Wire format

    [Fact]
    public void Queries_MatchTheFirmwareCommandTable()
    {
        Assert.Equal("SYSTem:COMMunicate:LAN:CONnected?", ConnectedQuery);
        Assert.Equal("SYSTem:COMMunicate:LAN:NETType? 1", ActiveModeQuery);
        Assert.Equal("SYSTem:COMMunicate:LAN:ADDRess?", AddressQuery);
    }

    #endregion

    #region GetWifiLinkStateAsync — reply parsing

    [Theory]
    [InlineData("CONNECTED", WifiLinkState.Connected)]
    [InlineData("APIDLE", WifiLinkState.AccessPointIdle)]
    [InlineData("NOLINK", WifiLinkState.NoLink)]
    [InlineData("INITFAULT", WifiLinkState.InitializationFault)]
    [InlineData("INIT", WifiLinkState.Initializing)]
    public async Task GetWifiLinkStateAsync_EachFirmwareMnemonic_MapsToItsState(string mnemonic, WifiLinkState expected)
    {
        var device = ConnectedDevice(mnemonic);

        var state = await device.GetWifiLinkStateAsync();

        Assert.Equal(expected, state);
        Assert.Equal(new[] { ErrorQueueQuery, ConnectedQuery, ErrorQueueQuery }, device.SentCommands);
    }

    [Fact]
    public async Task GetWifiLinkStateAsync_ReplyWithSurroundingWhitespaceAndBlankLines_StillParses()
    {
        var device = ConnectedDevice("", "  NOLINK\r");

        Assert.Equal(WifiLinkState.NoLink, await device.GetWifiLinkStateAsync());
    }

    [Theory]
    [InlineData("INITF")]       // a prefix of INITFAULT must not read as INIT
    [InlineData("INITIALIZING")] // starts with INIT, but is not INIT
    [InlineData("DISABLED")]     // the firmware's internal state, never a reply value
    public async Task GetWifiLinkStateAsync_UnknownMnemonic_ThrowsWithTheReply(string reply)
    {
        // Compared whole: INIT and INITFAULT share a prefix and mean opposite things, so a
        // prefix match would report a module that will never recover as one about to come up.
        var device = ConnectedDevice(reply);

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(() => device.GetWifiLinkStateAsync());

        Assert.Equal(ConnectedQuery, ex.Command);
        Assert.Equal(new[] { reply }, ex.RawDeviceResponse);
        Assert.Null(ex.ErrorCode);
    }

    [Fact]
    public async Task GetWifiLinkStateAsync_NoReply_ThrowsWithNothingToReport()
    {
        var device = ConnectedDevice();

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(() => device.GetWifiLinkStateAsync());

        Assert.Null(ex.ErrorCode);
        Assert.Empty(ex.RawDeviceResponse);
    }

    #endregion

    #region GetWifiLinkStateAsync — errors

    [Theory]
    [InlineData(WifiNotReadyOnTheWire, true)]
    [InlineData("**ERROR: -200, \"SYST:COMM:LAN: WiFi not ready (device powered up?)\"", true)]
    [InlineData(WifiNotReadyOnTheWire, false)]
    [InlineData("**ERROR: -200, \"SYST:COMM:LAN: WiFi not ready (device powered up?)\"", false)]
    public async Task GetWifiLinkStateAsync_WifiNotReadyMinus200_ReturnsUnavailableRatherThanThrowing(string refusal, bool volunteersErrors)
    {
        // WiFi disabled or the device in standby: an expected answer, reported as a value. Keyed
        // on the code alone, so the text the firmware happens to print does not matter, and read
        // from the error queue, so it holds once the firmware stops volunteering the line (#1162).
        var device = ConnectedDevice(refusal);
        device.VolunteersErrors = volunteersErrors;

        Assert.Equal(WifiLinkState.Unavailable, await device.GetWifiLinkStateAsync());
        Assert.Empty(device.ErrorQueue);
    }

    [Fact]
    public async Task GetWifiLinkStateAsync_WifiNotReadyWithAnEmptyQueue_RemovesItsOwnMinus200()
    {
        // The device queues the -200 it volunteers. Reported as a value, it must not be left
        // behind: on the bench, three standby polls left three -200s for the next reader of the
        // queue (stream-start confirmation) to mistake for its own refusal. The query's own
        // SYSTem:ERRor? pops it in the same exchange.
        var errorQueue = new Queue<string>();
        var device = StandbyDevice(errorQueue);

        Assert.Equal(WifiLinkState.Unavailable, await device.GetWifiLinkStateAsync());

        Assert.Empty(errorQueue);
        Assert.Equal(new[] { ErrorQueueQuery, ConnectedQuery, ErrorQueueQuery }, device.SentCommands);
    }

    [Fact]
    public async Task GetWifiLinkStateAsync_WifiNotReadyBehindAnOlderError_DrainsItAndReadsItsOwnMinus200()
    {
        // SYSTem:ERRor? pops the OLDEST entry, so an earlier -113 would be read as this query's
        // verdict, and a -113 maps to "unsupported". The drain ahead of the query clears it
        // (the same boundary every confirmed command uses, #1146), so the verdict is the -200.
        var errorQueue = new Queue<string>(new[] { CompetingCallersError });
        var device = StandbyDevice(errorQueue);
        device.VolunteersErrors = false;

        Assert.Equal(WifiLinkState.Unavailable, await device.GetWifiLinkStateAsync());

        Assert.Empty(errorQueue);
        Assert.Equal(new[] { ErrorQueueQuery, ErrorQueueQuery, ConnectedQuery, ErrorQueueQuery }, device.SentCommands);
    }

    [Fact]
    public async Task GetWifiLinkStateAsync_RepeatedStandbyPolls_DoNotGrowTheQueue()
    {
        var errorQueue = new Queue<string>();
        var device = StandbyDevice(errorQueue);

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(WifiLinkState.Unavailable, await device.GetWifiLinkStateAsync());
        }

        Assert.Empty(errorQueue);
    }

    [Fact]
    public async Task GetWifiLinkStateAsync_NoErrorQueueReplies_StillReadsTheVolunteeredMinus200()
    {
        // Today's firmware, with every SYSTem:ERRor? reply lost: the volunteered line is the only
        // verdict left, and it arrives with the query that caused it.
        var device = ConnectedDevice();
        device.Responder = command => command == ConnectedQuery ? new[] { WifiNotReadyOnTheWire } : Array.Empty<string>();

        Assert.Equal(WifiLinkState.Unavailable, await device.GetWifiLinkStateAsync());
    }

    [Fact]
    public async Task GetWifiLinkStateAsync_DrainStopsEarly_AnOlderRefusalIsNotBlamedOnTheQuery()
    {
        // The drain's reply is lost, so an older -113 is still queued when CONnected? goes out and
        // its SYSTem:ERRor? pops that -113, not anything of the query's. Read as the query's own
        // it would report the feature unsupported; instead the query's own answer decides.
        var device = DrainLosesItsReply(CompetingCallersError, "CONNECTED");

        Assert.Equal(WifiLinkState.Connected, await device.GetWifiLinkStateAsync());
    }

    [Fact]
    public async Task GetWifiLinkStateAsync_DrainStopsEarly_VolunteeredMinus200BesideAnOlderQueuedRefusal_ReturnsUnavailable()
    {
        // The query volunteers its own -200 while its SYSTem:ERRor? pops the older -113, in one
        // exchange. The -113 is set aside as not the query's; the volunteered -200 still decides
        // (Codex review on #1168).
        var device = DrainLosesItsReply(CompetingCallersError, WifiNotReadyOnTheWire);

        Assert.Equal(WifiLinkState.Unavailable, await device.GetWifiLinkStateAsync());
    }

    [Fact]
    public async Task GetWifiLinkStateAsync_QueuedBehindAReconnectToOlderFirmware_SendsNothingToTheNewBoard()
    {
        // A poll waits behind an exclusive operation that reconnects to a board below v3.9.0. The
        // feature gate runs once the poll holds the lock, against the board it would talk to, so
        // it sends nothing at all (Codex review on #1168).
        var device = ConnectedDevice("CONNECTED");
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnect = Task.Run(() => device.RunExclusiveAsync(async _ =>
        {
            held.SetResult();
            await release.Task.ConfigureAwait(false);
            device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.7.2" });
        }));
        await held.Task.WaitAsync(TimeSpan.FromSeconds(15));

        var poll = device.GetWifiLinkStateAsync();
        await Task.Delay(50);
        Assert.False(poll.IsCompleted, "The poll ran inside the other caller's exclusive operation.");

        release.SetResult();
        await reconnect.WaitAsync(TimeSpan.FromSeconds(15));

        await Assert.ThrowsAsync<FeatureNotSupportedException>(() => poll.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Empty(device.SentCommands);
    }

    [Fact]
    public async Task GetWifiLinkStateAsync_DrainStopsEarlyAndNoAnswer_ThrowsWithoutACode()
    {
        // As above, but the query says nothing of its own: the older -113 is not its verdict, so
        // the outcome is a query that did not answer, not "unsupported".
        var device = DrainLosesItsReply(CompetingCallersError);

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(() => device.GetWifiLinkStateAsync());

        Assert.Null(ex.ErrorCode);
    }

    [Fact]
    public async Task GetWifiLinkStateAsync_CompetingCallerBetweenDrainAndQuery_CannotGetIn()
    {
        // The drain and the query are two exchanges. Held only per exchange, the lock would let
        // another caller queue its own error in between, and the query's SYSTem:ERRor? would pop
        // that error as its verdict. The link-state read holds the operation lock across both,
        // so the competitor runs only after the query has read its own -200.
        var errorQueue = new Queue<string>();
        var device = StandbyDevice(errorQueue);
        var popReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.BeforeExchange = async index =>
        {
            if (index == 2) // the drain, then CONnected? with its SYSTem:ERRor?
            {
                popReached.SetResult();
                await releasePop.Task.ConfigureAwait(false);
            }
        };

        var link = Task.Run(() => device.GetWifiLinkStateAsync());
        await popReached.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(new[] { ErrorQueueQuery }, device.SentCommands);

        var competitor = Task.Run(async () =>
        {
            var drained = await device.DrainErrorQueueAsync();
            await device.QueryAsync(CompetingBadCommand);
            return drained;
        });
        await Task.Delay(100);
        Assert.False(competitor.IsCompleted, "The competing reader ran inside the link-state read.");

        releasePop.SetResult();
        await Task.WhenAll(link, competitor).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(WifiLinkState.Unavailable, await link);
        Assert.Empty(await competitor);                           // the poll's -200 was already gone
        Assert.Equal(new[] { CompetingCallersError }, errorQueue); // and the competitor's error survives
    }

    [Fact]
    public async Task GetActiveWifiModeAsync_InStandby_ReadsNull()
    {
        // Bench, firmware 3.9.0, SYSTem:POWer:STATe 0: NETType? 1 answers 0 with no error.
        var device = ConnectedDevice("0");

        Assert.Null(await device.GetActiveWifiModeAsync());
        Assert.Equal(new[] { ErrorQueueQuery, ActiveModeQuery, ErrorQueueQuery }, device.SentCommands);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetWifiLinkStateAsync_OtherScpiError_ThrowsWithItsCode(bool volunteersErrors)
    {
        var device = ConnectedDevice("**ERROR: -350, \"Queue overflow\"");
        device.VolunteersErrors = volunteersErrors;

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(() => device.GetWifiLinkStateAsync());

        Assert.Equal(-350, ex.ErrorCode);
        Assert.Equal(ConnectedQuery, ex.Command);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetWifiLinkStateAsync_UndefinedHeader_ThrowsFeatureNotSupported(bool volunteersErrors)
    {
        // A device reporting 3.9.0 whose firmware does not actually know the command: the wire
        // answer is authoritative, so it gets the typed gating exception (ADR 0001 backstop).
        var device = ConnectedDevice("**ERROR: -113, \"Undefined header\"");
        device.VolunteersErrors = volunteersErrors;

        var ex = await Assert.ThrowsAsync<FeatureNotSupportedException>(() => device.GetWifiLinkStateAsync());

        Assert.Equal(DeviceFeature.WifiLinkStatus, ex.Feature);
        Assert.Contains(CompetingCallersError, ex.RawDeviceResponse);
    }

    #endregion

    #region GetActiveWifiModeAsync

    [Theory]
    [InlineData("1", WifiMode.ExistingNetwork)]
    [InlineData("4", WifiMode.SelfHosted)]
    public async Task GetActiveWifiModeAsync_RunningMode_MapsToWifiMode(string reply, WifiMode expected)
    {
        var device = ConnectedDevice(reply);

        var mode = await device.GetActiveWifiModeAsync();

        Assert.Equal(expected, mode);
        Assert.Equal(new[] { ErrorQueueQuery, ActiveModeQuery, ErrorQueueQuery }, device.SentCommands);
    }

    [Fact]
    public async Task GetActiveWifiModeAsync_NoModeUp_ReturnsNull()
    {
        var device = ConnectedDevice("0");

        Assert.Null(await device.GetActiveWifiModeAsync());
    }

    [Theory]
    [InlineData("2")]
    [InlineData("STA")]
    public async Task GetActiveWifiModeAsync_UnknownReply_ThrowsWithTheReply(string reply)
    {
        var device = ConnectedDevice(reply);

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(() => device.GetActiveWifiModeAsync());

        Assert.Equal(new[] { reply }, ex.RawDeviceResponse);
        Assert.Equal(ActiveModeQuery, ex.Command);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetActiveWifiModeAsync_ScpiError_ThrowsWithItsCode(bool volunteersErrors)
    {
        // NETType? has no WiFi-not-ready refusal, so even -200 is a failed query here.
        var device = ConnectedDevice("**ERROR: -224, \"Illegal parameter value\"");
        device.VolunteersErrors = volunteersErrors;

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(() => device.GetActiveWifiModeAsync());

        Assert.Equal(-224, ex.ErrorCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetActiveWifiModeAsync_StagedValueFollowedByParameterNotAllowed_Throws(bool volunteersErrors)
    {
        // What firmware older than v3.9.0 sends back for NETType? 1: the staged mode, then -108
        // for the argument it did not read. The staged value must not pass for the active one.
        var device = ConnectedDevice("4", "**ERROR: -108, \"Parameter not allowed\"");
        device.VolunteersErrors = volunteersErrors;

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(() => device.GetActiveWifiModeAsync());

        Assert.Equal(-108, ex.ErrorCode);
    }

    #endregion

    #region GetActiveIpAddressAsync (#1087)

    [Theory]
    [InlineData("192.168.1.50", "192.168.1.50")]
    [InlineData("  10.0.0.7\r", "10.0.0.7")]
    [InlineData("\"172.16.4.2\"", "172.16.4.2")]
    public async Task GetActiveIpAddressAsync_Address_ReturnsIt(string reply, string expected)
    {
        var device = ConnectedDevice(reply);

        var address = await device.GetActiveIpAddressAsync();

        Assert.Equal(System.Net.IPAddress.Parse(expected), address);
        Assert.Equal(new[] { ErrorQueueQuery, AddressQuery, ErrorQueueQuery }, device.SentCommands);
    }

    [Fact]
    public async Task GetActiveIpAddressAsync_ZeroAddress_ReturnsNull()
    {
        // The firmware holds 0.0.0.0 while the link is down.
        var device = ConnectedDevice("0.0.0.0");

        Assert.Null(await device.GetActiveIpAddressAsync());
        Assert.Equal(new[] { ErrorQueueQuery, AddressQuery, ErrorQueueQuery }, device.SentCommands);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetActiveIpAddressAsync_WifiNotReadyMinus200_ReturnsNullAndRemovesItsOwnEntry(bool volunteersErrors)
    {
        // LAN:ADDRess? has the same SCPI_LANRequireWiFiReady guard as CONnected?: WiFi off or
        // standby is -200, queued and (today) volunteered. It is an answer ("no address"), read
        // from the queue, and the query's own SYSTem:ERRor? pops the entry.
        var errorQueue = new Queue<string>();
        var device = StandbyDevice(errorQueue, AddressQuery);
        device.VolunteersErrors = volunteersErrors;

        Assert.Null(await device.GetActiveIpAddressAsync());

        Assert.Empty(errorQueue);
        Assert.Equal(new[] { ErrorQueueQuery, AddressQuery, ErrorQueueQuery }, device.SentCommands);
    }

    [Fact]
    public async Task GetActiveIpAddressAsync_WifiNotReadyBehindAnOlderError_DrainsItAndReadsItsOwnMinus200()
    {
        var errorQueue = new Queue<string>(new[] { CompetingCallersError });
        var device = StandbyDevice(errorQueue, AddressQuery);
        device.VolunteersErrors = false;

        Assert.Null(await device.GetActiveIpAddressAsync());

        Assert.Empty(errorQueue);
    }

    [Theory]
    [InlineData("10.1")]           // IPAddress.TryParse alone would accept this short form
    [InlineData("1")]
    [InlineData("256.1.1.1")]
    [InlineData("fe80::1")]
    [InlineData("CONNECTED")]
    public async Task GetActiveIpAddressAsync_NotAnIPv4Address_ThrowsWithTheReply(string reply)
    {
        var device = ConnectedDevice(reply);

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(() => device.GetActiveIpAddressAsync());

        Assert.Equal(AddressQuery, ex.Command);
        Assert.Equal(new[] { reply }, ex.RawDeviceResponse);
    }

    [Fact]
    public async Task GetActiveIpAddressAsync_NoReply_Throws()
    {
        var device = ConnectedDevice();

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(() => device.GetActiveIpAddressAsync());

        Assert.Equal(AddressQuery, ex.Command);
        Assert.Empty(ex.RawDeviceResponse);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetActiveIpAddressAsync_OtherScpiError_ThrowsWithItsCode(bool volunteersErrors)
    {
        var device = ConnectedDevice("**ERROR: -350, \"Queue overflow\"");
        device.VolunteersErrors = volunteersErrors;

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(() => device.GetActiveIpAddressAsync());

        Assert.Equal(-350, ex.ErrorCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetActiveIpAddressAsync_UndefinedHeader_ThrowsFeatureNotSupported(bool volunteersErrors)
    {
        var device = ConnectedDevice("**ERROR: -113, \"Undefined header\"");
        device.VolunteersErrors = volunteersErrors;

        var ex = await Assert.ThrowsAsync<FeatureNotSupportedException>(() => device.GetActiveIpAddressAsync());

        Assert.Equal(DeviceFeature.WifiLinkStatus, ex.Feature);
    }

    [Theory]
    [InlineData("3.8.0")]
    [InlineData("")]
    public async Task GetActiveIpAddressAsync_BelowV3_9_0OrWithNoVersion_ThrowsFeatureNotSupportedWithoutSending(string firmware)
    {
        var device = ConnectedOn(firmware);

        var ex = await Assert.ThrowsAsync<FeatureNotSupportedException>(() => device.GetActiveIpAddressAsync());

        Assert.Equal(DeviceFeature.WifiLinkStatus, ex.Feature);
        Assert.Empty(device.SentCommands);
    }

    [Fact]
    public async Task GetActiveIpAddressAsync_Disconnected_ThrowsDeviceNotConnected()
    {
        var device = new TestableWifiDevice { FirmwareVersionOnConnect = "3.9.0" };

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => device.GetActiveIpAddressAsync());
        Assert.Empty(device.SentCommands);
    }

    [Fact]
    public async Task GetActiveIpAddressAsync_DoesNotTouchTheMetadata()
    {
        var device = ConnectedDevice("192.168.1.50");
        var before = device.Metadata;

        await device.GetActiveIpAddressAsync();

        Assert.Same(before, device.Metadata);
    }

    [Fact]
    public async Task GetActiveIpAddressAsync_OnAnImplementationWithoutIt_ThrowsNotSupported()
    {
        // The default interface body keeps implementations written before the member compiling.
        IWifiLinkStatusProvider provider = new LegacyProvider();

        await Assert.ThrowsAsync<NotSupportedException>(() => provider.GetActiveIpAddressAsync());
    }

    private sealed class LegacyProvider : IWifiLinkStatusProvider
    {
        public Task<WifiLinkState> GetWifiLinkStateAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(WifiLinkState.Connected);

        public Task<WifiMode?> GetActiveWifiModeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<WifiMode?>(null);
    }

    #endregion

    #region Feature gate and preconditions

    [Fact]
    public void RequirementTable_WifiLinkStatus_RequiresV3_9_0AndWifi()
    {
        var requirement = DeviceFeatureRequirements.For(DeviceFeature.WifiLinkStatus);

        Assert.Equal(new FirmwareVersion(3, 9, 0, 0, null, 0), requirement.MinVersion);
        Assert.Null(requirement.Boards);
        Assert.Equal(HardwareRequirement.Wifi, requirement.Hardware);
    }

    [Theory]
    [InlineData("3.8.0", false)]
    [InlineData("3.9.0", true)]
    public void Supports_WifiLinkStatus_AcrossTheV3_9_0Boundary(string firmware, bool expected)
    {
        var device = new TransportlessDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with
        {
            DeviceType = DeviceType.Nyquist1,
            Capabilities = DeviceCapabilities.FromDeviceType(DeviceType.Nyquist1),
            FirmwareVersion = firmware
        });

        Assert.Equal(expected, device.Supports(DeviceFeature.WifiLinkStatus));
    }

    [Theory]
    [InlineData("3.8.0")]
    [InlineData("")]
    public async Task BothQueries_BelowV3_9_0OrWithNoVersion_ThrowFeatureNotSupportedWithoutSending(string firmware)
    {
        var device = ConnectedOn(firmware);

        var linkEx = await Assert.ThrowsAsync<FeatureNotSupportedException>(() => device.GetWifiLinkStateAsync());
        var modeEx = await Assert.ThrowsAsync<FeatureNotSupportedException>(() => device.GetActiveWifiModeAsync());

        Assert.All(new[] { linkEx, modeEx }, ex =>
        {
            Assert.Equal(DeviceFeature.WifiLinkStatus, ex.Feature);
            Assert.Equal(new FirmwareVersion(3, 9, 0, 0, null, 0), ex.RequiredVersion);
            Assert.Empty(ex.RawDeviceResponse);
        });
        Assert.Empty(device.SentCommands);
    }

    [Fact]
    public async Task BothQueries_OnADeviceWithoutWifi_ThrowFeatureNotSupportedWithoutSending()
    {
        var device = ConnectedDevice("CONNECTED");
        device.UpdateMetadata(metadata => metadata with { Capabilities = new DeviceCapabilities { HasWifi = false } });

        await Assert.ThrowsAsync<FeatureNotSupportedException>(() => device.GetWifiLinkStateAsync());
        await Assert.ThrowsAsync<FeatureNotSupportedException>(() => device.GetActiveWifiModeAsync());
        Assert.Empty(device.SentCommands);
    }

    [Fact]
    public async Task BothQueries_Disconnected_ThrowDeviceNotConnectedRatherThanUnsupported()
    {
        // Connectivity is checked before the gate: a disconnected device is reported as such,
        // not as lacking a feature its stale (here, too-old) version says it lacks.
        var device = new TestableWifiDevice { FirmwareVersionOnConnect = "3.8.0" };

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => device.GetWifiLinkStateAsync());
        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => device.GetActiveWifiModeAsync());
        Assert.Empty(device.SentCommands);
    }

    [Fact]
    public async Task BothQueries_AlreadyCanceled_ThrowWithoutSending()
    {
        var device = ConnectedDevice("CONNECTED");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => device.GetWifiLinkStateAsync(cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => device.GetActiveWifiModeAsync(cts.Token));
        Assert.Empty(device.SentCommands);
    }

    [Fact]
    public void DaqifiStreamingDevice_ImplementsIWifiLinkStatusProvider()
    {
        Assert.IsAssignableFrom<IWifiLinkStatusProvider>(new TestableWifiDevice());
    }

    #endregion

    private static TestableWifiDevice ConnectedDevice(params string[] reply) => ConnectedOn("3.9.0", reply);

    /// <summary>
    /// A 3.9.0 device in standby with a FIFO SCPI error queue, answering the way the bench Nq1 did:
    /// <c>CONnected?</c> queues a -200 and (unless <see cref="TestableWifiDevice.VolunteersErrors"/>
    /// is cleared) volunteers it inline, and <c>SYSTem:ERRor?</c> pops the oldest entry.
    /// </summary>
    private static TestableWifiDevice StandbyDevice(Queue<string> errorQueue, string? refusedQuery = null)
    {
        var refused = refusedQuery ?? ConnectedQuery;
        var device = ConnectedDevice();
        device.Responder = command =>
        {
            if (command == refused)
            {
                errorQueue.Enqueue(StandbyQueueEntry);
                return device.VolunteersErrors ? new[] { WifiNotReadyOnTheWire } : Array.Empty<string>();
            }

            if (command == ErrorQueueQuery)
            {
                return new[] { errorQueue.Count > 0 ? errorQueue.Dequeue() : "0,\"No error\"" };
            }

            if (command == CompetingBadCommand)
            {
                errorQueue.Enqueue(CompetingCallersError);
                return device.VolunteersErrors ? new[] { "**ERROR: -113, \"Undefined header\"" } : Array.Empty<string>();
            }

            throw new InvalidOperationException($"Unexpected command '{command}'.");
        };
        return device;
    }

    /// <summary>
    /// A 3.9.0 device on strict firmware with <paramref name="olderEntry"/> already queued whose
    /// reply to the first <c>SYSTem:ERRor?</c> (the drain's) is lost, so the drain stops before the
    /// queue is empty. Every query answers <paramref name="answer"/> lines and queues nothing.
    /// </summary>
    private static TestableWifiDevice DrainLosesItsReply(string olderEntry, params string[] answer)
    {
        var errorQueue = new Queue<string>(new[] { olderEntry });
        var device = ConnectedDevice();
        var errorQueueReads = 0;
        device.Responder = command =>
        {
            if (command != ErrorQueueQuery)
            {
                return answer;
            }

            return ++errorQueueReads == 1
                ? Array.Empty<string>()
                : new[] { errorQueue.Count > 0 ? errorQueue.Dequeue() : "0,\"No error\"" };
        };
        return device;
    }

    private static TestableWifiDevice ConnectedOn(string firmware, params string[] reply)
    {
        var device = new TestableWifiDevice();
        device.CannedTextResponse.AddRange(reply);
        device.Connect();
        device.UpdateMetadata(metadata => metadata with
        {
            DeviceType = DeviceType.Nyquist1,
            Capabilities = DeviceCapabilities.FromDeviceType(DeviceType.Nyquist1),
            FirmwareVersion = firmware
        });
        return device;
    }

    /// <summary>
    /// A streaming device whose text exchange returns a canned reply, so the queries run through
    /// the real facade, collaborator and feature gate without a transport (mirrors
    /// <c>TestableWifiChipInfoDevice</c>).
    /// </summary>
    private sealed class TestableWifiDevice : DaqifiStreamingDevice
    {
        public TestableWifiDevice() : base("TestDevice")
        {
        }

        public List<string> SentCommands { get; } = new();
        public List<string> CannedTextResponse { get; } = new();

        /// <summary>
        /// Computes the reply to each command an exchange sent; when unset, a query gets
        /// <see cref="CannedTextResponse"/> and <c>SYSTem:ERRor?</c> pops <see cref="ErrorQueue"/>.
        /// </summary>
        public Func<string, string[]>? Responder { get; set; }

        /// <summary>
        /// The device's error queue when no <see cref="Responder"/> is set: every volunteered
        /// <c>**ERROR</c> line in <see cref="CannedTextResponse"/> queues its entry, as the firmware does.
        /// </summary>
        public Queue<string> ErrorQueue { get; } = new();

        /// <summary>
        /// Whether refusals are also printed inline as <c>**ERROR</c> lines (today's firmware);
        /// cleared, they are only queued (strict SCPI, daqifi-nyquist-firmware#1274).
        /// </summary>
        public bool VolunteersErrors { get; set; } = true;

        private List<string> ResponseTo(IEnumerable<string> commands)
        {
            var lines = new List<string>();
            foreach (var command in commands)
            {
                if (Responder != null)
                {
                    lines.AddRange(Responder(command));
                }
                else if (command == ErrorQueueQuery)
                {
                    lines.Add(ErrorQueue.Count > 0 ? ErrorQueue.Dequeue() : "0,\"No error\"");
                }
                else
                {
                    foreach (var line in CannedTextResponse)
                    {
                        if (line.StartsWith("**ERROR: ", StringComparison.Ordinal))
                        {
                            var entry = line["**ERROR: ".Length..];
                            var comma = entry.IndexOf(',', StringComparison.Ordinal);
                            ErrorQueue.Enqueue(entry[..comma] + "," + entry[(comma + 1)..].TrimStart());
                            if (!VolunteersErrors)
                            {
                                continue;
                            }
                        }

                        lines.Add(line);
                    }
                }
            }

            return lines;
        }

        /// <summary>Firmware version to report without connecting, for the disconnected case.</summary>
        public string FirmwareVersionOnConnect
        {
            set
            {
                UpdateMetadata(metadata => metadata with
                {
                    DeviceType = DeviceType.Nyquist1,
                    Capabilities = DeviceCapabilities.FromDeviceType(DeviceType.Nyquist1),
                    FirmwareVersion = value
                });
            }
        }

        public override void Send<T>(IOutboundMessage<T> message)
        {
            if (message is IOutboundMessage<string> stringMessage)
            {
                SentCommands.Add(stringMessage.Data);
            }
        }

        /// <summary>
        /// Runs before each exchange asks for the operation lock, with the exchange's 1-based
        /// index — the gap between two exchanges a competing caller would have to use.
        /// </summary>
        public Func<int, Task>? BeforeExchange { get; set; }

        private int _exchangeCount;

        /// <summary>A raw query through the same exchange, standing in for another caller's command.</summary>
        public Task<IReadOnlyList<string>> QueryAsync(string scpi)
            => ExecuteTextCommandAsync(() => Send(new ScpiMessage(scpi)));

        protected override async Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null,
            Func<Task>? finalizeAsync = null,
            bool keepBlankLines = false,
            CancellationToken cancellationToken = default)
        {
            if (BeforeExchange != null)
            {
                await BeforeExchange(Interlocked.Increment(ref _exchangeCount)).ConfigureAwait(false);
            }

            // Each exchange takes the device's operation lock, as the real text exchange does, and
            // like it runs nested when this flow already holds the lock (RunExclusiveAsync).
            return await RunExclusiveAsync(async ct =>
            {
                try
                {
                    if (prepareAsync != null)
                    {
                        await prepareAsync(ct).ConfigureAwait(false);
                    }

                    ct.ThrowIfCancellationRequested();
                    var first = SentCommands.Count;
                    setupAction();
                    return (IReadOnlyList<string>)ResponseTo(SentCommands.Skip(first).ToList());
                }
                finally
                {
                    if (finalizeAsync != null)
                    {
                        await finalizeAsync().ConfigureAwait(false);
                    }
                }
            }, cancellationToken).ConfigureAwait(false);
        }

        protected override async Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Func<CancellationToken, Task> setupActionAsync,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            CancellationToken cancellationToken = default)
        {
            var first = SentCommands.Count;
            await setupActionAsync(cancellationToken).ConfigureAwait(false);
            return ResponseTo(SentCommands.Skip(first).ToList());
        }
    }
}
