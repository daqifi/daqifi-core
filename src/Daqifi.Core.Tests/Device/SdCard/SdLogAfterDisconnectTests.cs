using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// What a disconnect does to an SD log. The MCP server tells its user that the board goes on
/// recording, so a change here has to change those texts too.
/// </summary>
public class SdLogAfterDisconnectTests
{
    [Fact]
    public async Task Disconnect_DuringAnSdLog_LeavesTheBoardRecording_AndTheNextConnectEndsIt()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        await device.StartSdCardLoggingAsync("new.bin").WaitAsync(SdBoardDouble.Bound);

        device.Disconnect();

        Assert.True(board.IsStreaming);
        Assert.DoesNotContain("SYSTem:StopStreamData", board.Commands);

        device.Connect();
        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.False(board.IsStreaming);
    }
}
