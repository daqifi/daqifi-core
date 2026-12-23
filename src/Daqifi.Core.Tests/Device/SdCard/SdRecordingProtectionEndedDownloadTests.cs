using Daqifi.Core.Device.SdCard;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static Daqifi.Core.Tests.Device.SdCard.SdDownloadTestSupport;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// The rules of <see cref="SdRecordingProtectionTests"/> for a live stream around a download that is
/// cancelled or fails.
/// </summary>
public class SdRecordingProtectionEndedDownloadTests
{
    private const string FileName = "log.bin";

    [Theory]
    [InlineData("idle")]
    [InlineData("full disk")]
    [InlineData("cancel")]
    public async Task StartStreaming_CalledDuringADownloadThatThenFails_KeepsTheRecording(string end)
    {
        // The start waits for the download, and goes out in the moment that ends it.
        var board = new SdBoardDouble { EndsFileAfterRefusal = true };
        using var device = await board.ConnectInitializedDeviceAsync();
        using var cancel = new CancellationTokenSource();
        var options = new SdCardDownloadOptions { IdleTimeout = TimeSpan.FromMilliseconds(750) };
        var download = device.DownloadSdCardFileAsync(
            FileName, end == "full disk" ? new FullDiskStream() : new MemoryStream(), null, options, cancel.Token);
        await board.Received("SYSTem:STORage:SD:GET");
        device.StartStreaming();
        Assert.DoesNotContain(board.Commands, IsStart);
        board.SendFileBytes(1000);
        await Task.Delay(50);
        board.SendFileBytes(1000);
        if (end == "cancel")
        {
            cancel.Cancel();
        }

        await Assert.ThrowsAnyAsync<Exception>(() => download.WaitAsync(SdBoardDouble.Bound));
        await Task.Delay(1500);

        // Held back, or sent after the board had confirmed that the card is off.
        Assert.Equal(SdBoardDouble.Recording, board.Card);
        await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);
        await board.Received("SYSTem:StartStreamData");
        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.False(board.SdEnabled);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 50)]
    [InlineData(true, 1000)]
    public async Task StartStreaming_AfterACancelAndADisconnectAtOnce_KeepsTheRecording(bool async, int delayMs)
    {
        // The disconnect can come before the download has stopped the board, which then keeps SD on.
        var board = new SdBoardDouble { Firmware = "3.9.1", ListedSize = 7_500_000 };
        using var device = await board.ConnectInitializedDeviceAsync();
        await CancelDownloadAsync(board, device);
        await Task.Delay(delayMs);
        if (async)
        {
            await device.DisconnectAsync().WaitAsync(SdBoardDouble.Bound);
        }
        else
        {
            device.Disconnect();
        }

        if (board.IsSendingFile)
        {
            board.EndFile(withMarker: false);
        }

        device.Connect();
        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);
        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.True(device.IsStreaming);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadSdCardFileAsync_FailsAfterItPausedALiveStream_StartsTheStreamAgain(bool diskIsFull)
    {
        var board = new SdBoardDouble { Firmware = "3.9.1" };
        using var device = await board.ConnectInitializedDeviceAsync();
        await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);
        var download = device.DownloadSdCardFileAsync(FileName, diskIsFull ? new FullDiskStream() : new MemoryStream());
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(50);

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => download.WaitAsync(SdBoardDouble.Bound));

        Assert.IsType(diskIsFull ? typeof(IOException) : typeof(SdCardTransferStalledException), failure);
        await board.Received("SYSTem:StartStreamData", times: 2);
        Assert.True(device.IsStreaming);
        Assert.True(board.IsStreaming);
        Assert.Equal(SdBoardDouble.Recording, board.Card);
    }
}
