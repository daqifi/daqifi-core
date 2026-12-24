using Daqifi.Core.Device;

namespace Daqifi.Mcp.Tests;

/// <summary>
/// What <c>connect_device</c> and the ways out of a connection put on the wire (issue #1237).
/// </summary>
public class ReadOnlyConnectTests
{
    private const string DeviceId = LoopbackBoard.DeviceId;

    /// <summary>
    /// Everything a read-only connect sends. All but the first only ask. The first switches off the
    /// echo of this connection's own console, without which its replies cannot be read.
    /// </summary>
    private static readonly string[] ReadOnlyConnect =
    [
        "SYSTem:ECHO -1",
        "SYSTem:SYSInfoPB?",
        "CONFigure:CAPabilities:APIVersion?",
        "CONFigure:CAPabilities:JSON?",
        "SYSTem:STReam:START?",
    ];

    [Fact]
    public async Task ReadOnly_ConnectingAndLeaving_OnlyAsksTheBoard()
    {
        await using var board = new LoopbackBoard();
        var agent = board.NewAgent(readOnly: true);

        // Twice, because a dropped or closed connection is only ever reopened by another
        // connect_device: this server does not switch Core's automatic reconnect on.
        for (var connection = 0; connection < 2; connection++)
        {
            await agent.ConnectAsync(DeviceId, CancellationToken.None);
            Assert.True((await agent.DisconnectAsync(DeviceId)).WasConnected);
            Assert.Equal(ReadOnlyConnect, await board.NextSessionAsync());
        }

        await agent.ConnectAsync(DeviceId, CancellationToken.None);
        await agent.ShutdownAsync();
        Assert.Equal(ReadOnlyConnect, await board.NextSessionAsync());
    }

    [Fact]
    public async Task Writable_Connecting_StillTakesControlOfTheBoard()
    {
        await using var board = new LoopbackBoard();
        var agent = board.NewAgent(readOnly: false);

        await agent.ConnectAsync(DeviceId, CancellationToken.None);
        await agent.DisconnectAsync(DeviceId);

        Assert.Equal(
            [
                "SYSTem:StopStreamData",
                "SYSTem:ERRor?",
                "SYSTem:ECHO -1",
                "SYSTem:POWer:STATe 1",
                "SYSTem:STReam:FORmat 0",
                "SYSTem:SYSInfoPB?",
                "CONFigure:CAPabilities:APIVersion?",
                "CONFigure:CAPabilities:JSON?",
                "SYSTem:STReam:START?",
                "PWM:CHannel:ENable? 0",
            ],
            await board.NextSessionAsync());
    }

    // Firmware 3.10.0 describes itself to nobody while it streams or records (#1233).
    [Fact]
    public async Task ReadOnly_ABoardThatRefusesDuringASession_IsLeftAlone_AndTheErrorSaysWhatToDo()
    {
        await using var board = new LoopbackBoard { SessionIsLive = true };
        var agent = board.NewAgent(readOnly: true);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.ConnectAsync(DeviceId, CancellationToken.None));

        Assert.IsType<ScpiInitializationErrorException>(ex.InnerException);
        Assert.Contains("streaming or recording", ex.Message);
        Assert.Contains("--read-only", ex.Message);
        Assert.Contains("connect again", ex.Message);
        Assert.Empty(agent.ListConnected().Devices);
        Assert.Equal(["SYSTem:ECHO -1"], await board.NextSessionAsync());
    }

    // The same refusal on the connection that carries the stream, where that firmware is silent
    // about it and the connect only runs out of time.
    [Fact]
    public void ReadOnly_ABoardThatNeverDescribesItself_GetsTheSameAdvice()
    {
        var ex = DaqifiAgent.ReadOnlyConnectRefused(new ChannelPopulationTimeoutException("No answer."));

        Assert.StartsWith("No answer.", ex.Message);
        Assert.Contains("--read-only", ex.Message);
        Assert.Contains("connect again", ex.Message);
    }
}
