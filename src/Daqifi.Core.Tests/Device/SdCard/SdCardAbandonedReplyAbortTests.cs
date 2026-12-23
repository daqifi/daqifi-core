using Daqifi.Core.Device;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// The rules of <see cref="SdCardAbandonedReplyTests"/> on firmware that can stop a transfer.
/// </summary>
public class SdCardAbandonedReplyAbortTests
{
    private const string FileName = "log.bin";

    [Fact]
    public async Task DownloadSdCardFileAsync_CancelledOnFirmwareThatCanStop_StopsTheBoard()
    {
        var board = new SdBoardDouble { Firmware = "3.9.1" };
        using var device = await board.ConnectInitializedDeviceAsync();
        using var cancel = new CancellationTokenSource();
        var download = device.DownloadSdCardFileAsync(FileName, new MemoryStream(), null, cancel.Token);
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(1000);
        Assert.DoesNotContain("SYSTem:STORage:SD:ABORt", board.Commands);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(SdBoardDouble.Bound));

        // This board never ends the file on its own.
        var start = device.StartStreamingAsync();
        await board.Received("SYSTem:StartStreamData");
        await start.WaitAsync(SdBoardDouble.Bound);

        // The board has dealt with the last one before it says that the card is off, so none can
        // meet the next transfer.
        var commands = board.Commands.ToList();
        Assert.True(commands.LastIndexOf("SYSTem:STORage:SD:ABORt") < commands.IndexOf("SYSTem:STORage:SD:ENAble?"));
        Assert.Equal(0, board.QueuedErrors);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTheBoardMissesTheFirstAbort_StopsItWithTheNext()
    {
        // As when it comes before the board has begun to send, which clears it. A board sends no
        // answer to a question that directly follows one, so none may.
        var board = new SdBoardDouble { Firmware = "3.9.1", MissedAborts = 1 };
        using var device = await board.ConnectInitializedDeviceAsync();
        using var cancel = new CancellationTokenSource();
        var download = device.DownloadSdCardFileAsync(FileName, new MemoryStream(), null, cancel.Token);
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(1000);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(SdBoardDouble.Bound));

        await board.Received("SYSTem:COMMunicate:LAN:ENAbled 1");

        var commands = board.Commands.ToList();
        Assert.Equal(2, commands.Count(command => command == "SYSTem:STORage:SD:ABORt"));
        Assert.True(device.IsConnected);
        Assert.False(board.SdEnabled);
    }

    [Theory]
    [InlineData("3.4.4", false)]
    [InlineData("3.9.1", true)]
    public async Task DownloadSdCardFileAsync_Complete_SendsNoAbort(string firmware, bool aborts)
    {
        var board = new SdBoardDouble { Firmware = firmware };
        using var device = await board.ConnectInitializedDeviceAsync();
        Assert.Equal(aborts, device.Supports(DeviceFeature.SdTransferAbort));
        var download = device.DownloadSdCardFileAsync(FileName, new MemoryStream());
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(1000);
        board.EndFile();
        await download.WaitAsync(SdBoardDouble.Bound);

        await device.StartSdCardLoggingAsync("new.bin").WaitAsync(SdBoardDouble.Bound);

        Assert.DoesNotContain("SYSTem:STORage:SD:ABORt", board.Commands);
    }
}
