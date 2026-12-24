namespace Daqifi.Mcp.Tests;

/// <summary>
/// What the live-data tools answer when the board does not start the stream they ask for. No
/// sample arrives then, and an empty result reads like an input with nothing on it.
/// </summary>
public class RefusedStreamTests
{
    [Fact]
    public async Task CaptureSamples_BoardRefusesTheStart_SaysSoAndNamesTheReason()
    {
        await using var board = new LoopbackBoard { StartRefusal = "-200,\"Execution error\"" };
        var agent = await ReadyAgentAsync(board);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.CaptureSamplesAsync(
                LoopbackBoard.DeviceId, durationMs: 100, maxRows: 10, exportCsv: false, CancellationToken.None));

        Assert.Contains("did not start", ex.Message);
        Assert.Contains("-200,\"Execution error\"", ex.Message);
        await agent.DisconnectAsync(LoopbackBoard.DeviceId);
    }

    [Fact]
    public async Task ReadChannelValues_BoardRefusesTheStart_SaysSo()
    {
        await using var board = new LoopbackBoard { StartRefusal = "-200,\"Execution error\"" };
        var agent = await ReadyAgentAsync(board);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.ReadChannelValuesAsync(LoopbackBoard.DeviceId, timeoutMs: 100, CancellationToken.None));

        Assert.Contains("did not start", ex.Message);
        await agent.DisconnectAsync(LoopbackBoard.DeviceId);
    }

    [Fact]
    public async Task CaptureSamples_BoardStreamsButNoSampleArrivesInTheWindow_IsStillAnEmptyCapture()
    {
        await using var board = new LoopbackBoard();
        var agent = await ReadyAgentAsync(board);

        var result = await agent.CaptureSamplesAsync(
            LoopbackBoard.DeviceId, durationMs: 100, maxRows: 10, exportCsv: false, CancellationToken.None);

        Assert.Empty(result.Rows);
        Assert.True(result.StartedStream);
        await agent.DisconnectAsync(LoopbackBoard.DeviceId);
    }

    private static async Task<DaqifiAgent> ReadyAgentAsync(LoopbackBoard board)
    {
        var agent = board.NewAgent(readOnly: false);
        await agent.ConnectAsync(LoopbackBoard.DeviceId, CancellationToken.None);
        await agent.ConfigureAnalogChannelsAsync(LoopbackBoard.DeviceId, [0], CancellationToken.None);
        return agent;
    }
}
