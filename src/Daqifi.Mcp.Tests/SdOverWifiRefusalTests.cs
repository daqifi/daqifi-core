namespace Daqifi.Mcp.Tests;

/// <summary>What a user is told whose board is on WiFi, when the SD card needs USB.</summary>
public class SdOverWifiRefusalTests
{
    // An update must not be the advice: a log cannot be started over WiFi after it either.
    [Theory]
    [InlineData("3.10.0")]
    [InlineData("3.10.1")]
    public async Task StartingALog_AsksForUsb_NotForNewerFirmware(string firmware)
    {
        await using var board = new LoopbackBoard { Firmware = firmware, StreamingAnswer = "0" };
        var agent = board.NewAgent(readOnly: false);
        await agent.ConnectAsync(LoopbackBoard.DeviceId, CancellationToken.None);
        board.ForgetCommands();

        var ex = await Assert.ThrowsAnyAsync<Exception>(
            () => agent.SdLogs.StartLoggingAsync(LoopbackBoard.DeviceId, null, WireSdLogFormat.Protobuf, CancellationToken.None));

        Assert.Contains("over USB", ex.Message);
        Assert.Contains("start_capture", ex.Message);
        Assert.DoesNotContain("3.10", ex.Message);
        await agent.DisconnectAsync(LoopbackBoard.DeviceId);
        Assert.DoesNotContain(await board.NextSessionAsync(), c => c.Contains("SD:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadingTheCardWithOldFirmware_SaysThatUsbWorksWithoutAnUpdate()
    {
        await using var board = new LoopbackBoard { Firmware = "3.10.0", StreamingAnswer = "0" };
        var agent = board.NewAgent(readOnly: false);
        await agent.ConnectAsync(LoopbackBoard.DeviceId, CancellationToken.None);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.SdLogs.ListSdFilesAsync(LoopbackBoard.DeviceId, CancellationToken.None));

        Assert.Contains("has 3.10.0", ex.Message);
        Assert.Contains("Over USB it works without an update", ex.Message);
        await agent.DisconnectAsync(LoopbackBoard.DeviceId);
    }
}
