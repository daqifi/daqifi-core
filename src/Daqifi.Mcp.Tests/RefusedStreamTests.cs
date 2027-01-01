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
        await using var board = new LoopbackBoard { StreamingAnswer = "0", StartRefusal = "-200,\"Execution error\"" };
        var agent = await ReadyAgentAsync(board);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.Captures.CaptureSamplesAsync(
                LoopbackBoard.DeviceId, durationMs: 100, maxRows: 10, exportCsv: false, CancellationToken.None));

        Assert.Contains("did not start", ex.Message);
        Assert.Contains("-200,\"Execution error\"", ex.Message);
        await agent.DisconnectAsync(LoopbackBoard.DeviceId);
    }

    [Fact]
    public async Task ReadChannelValues_BoardRefusesTheStart_SaysSo()
    {
        await using var board = new LoopbackBoard { StreamingAnswer = "0", StartRefusal = "-200,\"Execution error\"" };
        var agent = await ReadyAgentAsync(board);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.Captures.ReadChannelValuesAsync(LoopbackBoard.DeviceId, timeoutMs: 100, CancellationToken.None));

        Assert.Contains("did not start", ex.Message);
        await agent.DisconnectAsync(LoopbackBoard.DeviceId);
    }

    [Fact]
    public async Task CaptureSamples_BoardStreamsButNoSampleArrivesInTheWindow_IsStillAnEmptyCapture()
    {
        await using var board = new LoopbackBoard { StreamingAnswer = "0" };
        var agent = await ReadyAgentAsync(board);

        var result = await agent.Captures.CaptureSamplesAsync(
            LoopbackBoard.DeviceId, durationMs: 100, maxRows: 10, exportCsv: false, CancellationToken.None);

        Assert.Empty(result.Rows);
        Assert.True(result.StartedStream);
        await agent.DisconnectAsync(LoopbackBoard.DeviceId);
    }

    /// <summary>
    /// The board takes a start during the stream of another program, and its samples would be reported
    /// under the wrong channels. Nothing goes out but the question, also not the pin of a stimulus.
    /// </summary>
    [Theory]
    [InlineData("1", "0", "Another program streams or records")]
    [InlineData("1", "2", "Another program streams or records")]
    [InlineData(null, "0", "did not say whether another program")]
    public async Task ALiveCapture_WhileTheBoardMayStreamForAnotherProgram_OnlyAsks(
        string? streams, string streamsTo, string message)
    {
        await using var board = new LoopbackBoard { StreamingAnswer = streams, StreamsTo = streamsTo };
        var agent = await ReadyAgentAsync(board);
        Func<Task>[] captures =
        [
            () => agent.Captures.ReadChannelValuesAsync(LoopbackBoard.DeviceId, timeoutMs: 100, CancellationToken.None),
            () => agent.Captures.CaptureSamplesAsync(
                LoopbackBoard.DeviceId, durationMs: 100, maxRows: 10, exportCsv: false, CancellationToken.None),
        ];
        await Task.Delay(100);
        board.ForgetCommands();

        foreach (var capture in captures)
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(capture);
            Assert.Contains(message, ex.Message);
        }

        await agent.DisconnectAsync(LoopbackBoard.DeviceId);
        Assert.All(await board.NextSessionAsync(), command => Assert.EndsWith("?", command));
    }

    private static async Task<DaqifiAgent> ReadyAgentAsync(LoopbackBoard board)
    {
        var agent = board.NewAgent(readOnly: false);
        await agent.ConnectAsync(LoopbackBoard.DeviceId, CancellationToken.None);
        await agent.ConfigureAnalogChannelsAsync(LoopbackBoard.DeviceId, [0], CancellationToken.None);
        return agent;
    }
}
