using Daqifi.Mcp;

namespace Daqifi.Mcp.Tests;

public class ServerOptionsTests
{
    [Fact]
    public void Parse_NoArgs_DefaultsToControlWithNoClamp()
    {
        var options = ServerOptions.Parse(Array.Empty<string>());
        Assert.False(options.ReadOnly);
        Assert.Null(options.MaxSampleRateHz);
    }

    [Fact]
    public void Parse_ReadOnlyFlag_SetsReadOnly()
    {
        Assert.True(ServerOptions.Parse(new[] { "--read-only" }).ReadOnly);
    }

    [Fact]
    public void Parse_MaxSampleRate_SetsClamp()
    {
        Assert.Equal(500, ServerOptions.Parse(new[] { "--max-sample-rate-hz", "500" }).MaxSampleRateHz);
    }

    [Fact]
    public void Parse_UnknownFlag_Throws()
    {
        var ex = Assert.Throws<ArgumentException>(() => ServerOptions.Parse(new[] { "--not-a-flag" }));
        Assert.Contains("--not-a-flag", ex.Message);
    }

    [Fact]
    public void Parse_MaxSampleRate_MissingValue_Throws()
    {
        var ex = Assert.Throws<ArgumentException>(() => ServerOptions.Parse(new[] { "--max-sample-rate-hz" }));
        Assert.Contains("requires a value", ex.Message);
    }

    [Fact]
    public void Parse_ReadOnlyTypo_Throws()
    {
        var ex = Assert.Throws<ArgumentException>(() => ServerOptions.Parse(new[] { "--read-onyl" }));
        Assert.Contains("--read-onyl", ex.Message);
    }

    // An option in the rate's value slot is a missing value. Consumed as a rate it would never reach
    // its own case, so "--read-only" would be dropped and writes left enabled. A single-dash typo is
    // an option too.
    [Theory]
    [InlineData("--read-only")]
    [InlineData("--read-onyl")]
    [InlineData("--no-version-check")]
    [InlineData("-read-only")]
    [InlineData("-")]
    [InlineData("-5")]
    public void Parse_MaxSampleRate_FollowedByAnOption_Throws(string next)
    {
        var ex = Assert.Throws<ArgumentException>(
            () => ServerOptions.Parse(new[] { "--max-sample-rate-hz", next }));
        Assert.Contains("requires a value", ex.Message);
        Assert.Contains(next, ex.Message);
    }

    [Fact]
    public void Parse_PortsAndAddresses_AreCollected()
    {
        var options = ServerOptions.Parse(
            ["--serial-port", "COM5", "--wifi-host", "192.0.2.7", "--serial-port", "/dev/ttyACM0"]);

        Assert.Equal(["COM5", "/dev/ttyACM0"], options.SerialPorts);
        Assert.Equal(["192.0.2.7"], options.WifiHosts.Select(h => h.ToString()));
        Assert.True(options.RestrictsDiscovery);
        Assert.False(ServerOptions.Parse([]).RestrictsDiscovery);
    }

    // Dropped silently, any of these would let the server open every port after all.
    [Theory]
    [InlineData("--serial-port")]
    [InlineData("--serial-port", "")]
    [InlineData("--serial-port", "--read-only")]
    [InlineData("--wifi-host")]
    [InlineData("--wifi-host", "--read-only")]
    [InlineData("--wifi-host", "my-board")]
    public void Parse_PortOrAddressWithoutAUsableValue_Throws(params string[] args)
    {
        var ex = Assert.Throws<ArgumentException>(() => ServerOptions.Parse(args));
        Assert.Contains(args[0], ex.Message);
    }

    // Ignored, each of these would start the server without the limit that the operator asked for.
    [Theory]
    [InlineData("fast")]
    [InlineData("0")]
    [InlineData("1.5")]
    [InlineData("1,000")]
    [InlineData("1kHz")]
    [InlineData("99999999999")]
    public void Parse_MaxSampleRate_NotAWholeNumberOfAtLeastOne_Throws(string value)
    {
        var ex = Assert.Throws<ArgumentException>(
            () => ServerOptions.Parse(new[] { "--max-sample-rate-hz", value }));
        Assert.Contains("--max-sample-rate-hz", ex.Message);
        Assert.Contains($"'{value}'", ex.Message);
    }
}

public class DaqifiAgentTests
{
    private static DaqifiAgent NewAgent() => new(new ServerOptions());

    [Fact]
    public void ListConnected_StartsEmpty()
    {
        Assert.Empty(NewAgent().ListConnected().Devices);
    }

    [Fact]
    public void GetStatus_UnknownDevice_ThrowsWithActionableMessage()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => NewAgent().GetStatus("serial:NOPE"));
        Assert.Contains("not connected", ex.Message);
        Assert.Contains("connect_device", ex.Message);
    }

    [Fact]
    public async Task ConnectAsync_UnknownDeviceId_Throws()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => NewAgent().ConnectAsync("never-discovered", CancellationToken.None));
        Assert.Contains("discover_devices", ex.Message);
    }

    // A timeout below the identify handshake returns an empty list before the device could ever
    // answer, indistinguishable from "no device attached" (#448). The handshake measured ~830 ms
    // when the floor was set and ~320-430 ms after #486; the floor stays at 1000 ms for the reasons
    // on MinDiscoveryTimeoutMs. These pin the clamp directly rather than through a real discovery run.
    [Theory]
    [InlineData(0)]
    [InlineData(250)]   // the old floor — must no longer be honored
    [InlineData(999)]
    public void ClampDiscoveryTimeout_BelowFloor_ClampsToFloor(int timeoutMs)
    {
        Assert.Equal(
            TimeSpan.FromMilliseconds(DaqifiAgent.MinDiscoveryTimeoutMs),
            DaqifiAgent.ClampDiscoveryTimeout(timeoutMs));
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(2000)]
    [InlineData(30_000)]
    public void ClampDiscoveryTimeout_WithinRange_IsUnchanged(int timeoutMs)
    {
        Assert.Equal(TimeSpan.FromMilliseconds(timeoutMs), DaqifiAgent.ClampDiscoveryTimeout(timeoutMs));
    }

    [Fact]
    public void ClampDiscoveryTimeout_AboveCeiling_ClampsTo30Seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), DaqifiAgent.ClampDiscoveryTimeout(60_000));
    }

    [Fact]
    public async Task Disconnect_UnknownDevice_SaysSoRatherThanThrows()
    {
        var result = await NewAgent().DisconnectAsync("serial:NOPE");

        Assert.Equal("serial:NOPE", result.DeviceId);
        Assert.False(result.WasConnected);
    }

    [Fact]
    public async Task SetDigitalDirection_UnknownDevice_ThrowsWithActionableMessage()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => NewAgent().SetDigitalDirectionAsync("serial:NOPE", 0, WireDigitalDirection.Output));
        Assert.Contains("connect_device", ex.Message);
    }

    [Fact]
    public async Task SetDigitalOutput_UnknownDevice_ThrowsWithActionableMessage()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => NewAgent().SetDigitalOutputAsync("serial:NOPE", 3, high: true));
        Assert.Contains("connect_device", ex.Message);
    }

    [Fact]
    public async Task SetPwmOutput_UnknownDevice_ThrowsWithActionableMessage()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => NewAgent().SetPwmOutputAsync("serial:NOPE", 4, dutyCyclePercent: 50, frequencyHz: 1000));
        Assert.Contains("connect_device", ex.Message);
    }
}

/// <summary>
/// The one piece of sample-rate policy this server still owns after #481 moved the device half
/// into <c>Daqifi.Core</c>: the operator's <c>--max-sample-rate-hz</c> clamp. The cases below are
/// the ones that survived from <c>SampleRateCapCalculatorTests</c>; the rest moved down to
/// <c>SampleRateCapTests</c> with the logic.
/// </summary>
public class ServerRateClampTests
{
    [Fact]
    public void NoServerOption_LeavesTheDeviceCapAlone()
    {
        Assert.Equal(7746, BoardAccess.ApplyServerRateClamp(7746, maxSampleRateHzOption: null));
    }

    [Fact]
    public void ServerOptionBelowTheDeviceCap_Wins()
    {
        Assert.Equal(500, BoardAccess.ApplyServerRateClamp(7746, maxSampleRateHzOption: 500));
    }

    [Fact]
    public void ServerOptionAboveTheDeviceCap_DoesNotRaiseIt()
    {
        Assert.Equal(7746, BoardAccess.ApplyServerRateClamp(7746, maxSampleRateHzOption: 50000));
    }

    [Fact]
    public void ZeroDeviceCap_StaysZero()
    {
        // Nothing enabled: the server option cannot conjure capacity the device does not have.
        Assert.Equal(0, BoardAccess.ApplyServerRateClamp(0, maxSampleRateHzOption: 500));
    }
}
