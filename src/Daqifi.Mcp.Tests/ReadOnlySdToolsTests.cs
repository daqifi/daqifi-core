namespace Daqifi.Mcp.Tests;

/// <summary>
/// Core stops the board before it reads the card, so a <c>--read-only</c> server must first know that
/// there is no stream or recording to end (issue #1237). These are the refusals.
/// </summary>
public class ReadOnlySdToolsRefusalTests
{
    [Theory]
    [InlineData("1", "is streaming or recording")]
    [InlineData("**ERROR: -221, \"Settings conflict\"", "is streaming or recording")]
    [InlineData("**ERROR: -200, \"Execution error\"", "did not say")]
    [InlineData("maybe", "did not say")]
    [InlineData(null, "did not say")]
    public async Task ABoardThatIsNotKnownToBeIdle_IsOnlyAsked(string? answer, string expected)
    {
        await using var board = new LoopbackBoard { StreamingAnswer = answer };
        var agent = board.NewAgent(readOnly: true);
        await agent.ConnectAsync(LoopbackBoard.DeviceId, CancellationToken.None);
        board.ForgetCommands();

        foreach (var tool in SdTool.All)
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => tool.Call(agent));
            Assert.Contains(expected, ex.Message);
            Assert.Contains("--read-only", ex.Message);
        }

        await agent.DisconnectAsync(LoopbackBoard.DeviceId);
        // Without an answer, the next tool first asks who the board is: that reply shows that no late answer is left.
        string[] asked = answer == null ? [LoopbackBoard.AskIfBusy, LoopbackBoard.AskWhichBoard] : [LoopbackBoard.AskIfBusy];
        Assert.Equal(asked, await board.NextSessionAsync());
    }

    // The download lists the card first, which can take seconds.
    [Fact]
    public async Task ADownload_AsksAgainAfterItsListing()
    {
        await using var board = new LoopbackBoard { StreamingAnswer = "0", StreamsAfterListing = true };
        var agent = board.NewAgent(readOnly: true);
        await agent.ConnectAsync(LoopbackBoard.DeviceId, CancellationToken.None);
        board.ForgetCommands();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => SdTool.Download.Call(agent));
        Assert.Contains("is streaming or recording", ex.Message);

        await agent.DisconnectAsync(LoopbackBoard.DeviceId);
        Assert.Equal(
            [LoopbackBoard.AskIfBusy, LoopbackBoard.AskWhichBoard, .. SdTool.List.Commands],
            await board.NextSessionAsync());
    }
}

/// <summary>What the same tools send to an idle board, in a class of its own to run in parallel.</summary>
public class ReadOnlySdToolsIdleBoardTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheCardIsRead_AfterTheBoardWasAsked(bool readOnly)
    {
        await using var board = new LoopbackBoard { StreamingAnswer = "0" };
        var agent = board.NewAgent(readOnly);

        foreach (var tool in SdTool.All)
        {
            await agent.ConnectAsync(LoopbackBoard.DeviceId, CancellationToken.None);
            board.ForgetCommands();

            await tool.Call(agent);

            await agent.DisconnectAsync(LoopbackBoard.DeviceId);
            string[] asked = readOnly
                ? [LoopbackBoard.AskIfBusy, LoopbackBoard.AskWhichBoard]
                : [LoopbackBoard.AskWhichBoard, LoopbackBoard.AskIfBusy];
            Assert.Equal([.. asked, .. tool.Commands], await board.NextSessionAsync());
        }
    }

    // Without --read-only too: the list of files is not what somebody expects to end a test.
    [Theory]
    [InlineData("0")] // It streams over USB.
    [InlineData("2")] // It records to its card.
    public async Task WhileAnotherProgramStreamsOrRecords_TheCardIsNotRead_AndTheErrorSaysWhatToDo(string streamsTo)
    {
        await using var board = new LoopbackBoard { StreamingAnswer = "1", StreamsTo = streamsTo };
        var agent = board.NewAgent(readOnly: false);
        await agent.ConnectAsync(LoopbackBoard.DeviceId, CancellationToken.None);
        board.ForgetCommands();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => SdTool.List.Call(agent));
        Assert.Contains("Another program is streaming or recording", ex.Message);
        Assert.Contains("connect_device", ex.Message);

        await agent.DisconnectAsync(LoopbackBoard.DeviceId);
        Assert.Equal(
            [LoopbackBoard.AskWhichBoard, LoopbackBoard.AskIfBusy, "SYSTem:STReam:INTerface?"],
            await board.NextSessionAsync());
    }
}

/// <summary>An SD tool that <c>--read-only</c> allows, and what it sends over WiFi to read the card.</summary>
internal sealed record SdTool(Func<DaqifiAgent, Task> Call, string[] Commands)
{
    internal static readonly SdTool List = new(
        agent => agent.SdLogs.ListSdFilesAsync(LoopbackBoard.DeviceId, CancellationToken.None),
        [
            "SYSTem:ERRor?", "SYSTem:STORage:SD:ENAble 1",
            "SYSTem:STORage:SD:LIST?", "SYSTem:STORage:SD:ENAble 0",
        ]);

    internal static readonly SdTool Storage = new(
        agent => agent.SdLogs.GetSdStorageAsync(LoopbackBoard.DeviceId, CancellationToken.None),
        [
            "SYSTem:ERRor?", "SYSTem:STORage:SD:ENAble 1",
            "SYSTem:STORage:SD:SPACe?", "SYSTem:STORage:SD:ENAble 0",
        ]);

    /// <summary>Lists the card first, to find the file.</summary>
    internal static readonly SdTool Download = new(
        async agent => File.Delete(
            (await agent.SdLogs.DownloadSdFileAsync(
                LoopbackBoard.DeviceId, "log.bin", exportCsv: false, CancellationToken.None)).FilePath),
        [.. List.Commands, "SYSTem:ECHO -1", "SYSTem:ECHO?", "SYSTem:STORage:SD:GET \"log.bin\""]);

    internal static readonly SdTool[] All = [List, Storage, Download];
}
