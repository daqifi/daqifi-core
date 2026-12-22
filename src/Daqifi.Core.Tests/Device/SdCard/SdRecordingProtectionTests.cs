using Daqifi.Core.Communication;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// A live stream does not write over the last recording on the SD card.
/// </summary>
public class SdRecordingProtectionTests
{
    private const string FileName = "log.bin";

    #region Live stream start

    [Theory]
    [InlineData(StreamInterface.Usb)]
    [InlineData(StreamInterface.SdCard)]
    [InlineData(StreamInterface.All)]
    public async Task StartStreaming_OnABoardLeftWithSdLoggingOn_KeepsTheRecording(StreamInterface left)
    {
        // Core sends nothing before the start here, so nothing it tracks can say the card is on.
        var board = new SdBoardDouble { SdEnabled = true, Interface = left };
        using var device = board.ConnectDevice();

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.False(board.SdEnabled);
        Assert.Equal(StreamInterface.Usb, board.Interface);
        Assert.Equal(["SYSTem:STORage:SD:ENAble 0", "SYSTem:StartStreamData 100"], board.Commands);
    }

    [Fact]
    public async Task StartStreaming_EachTime_SwitchesSdLoggingOff()
    {
        // Another program can switch it on between two streams of this one.
        var board = new SdBoardDouble();
        using var device = board.ConnectDevice();
        device.StartStreaming();
        device.StopStreaming();
        await board.Received("SYSTem:StopStreamData");
        board.SdEnabled = true;

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData", times: 2);

        Assert.Equal(SdBoardDouble.Recording, board.Card);
    }

    [Fact]
    public async Task StartStreaming_HeldBackBehindAnOperation_SwitchesSdLoggingOffWhenItGoesOut()
    {
        var board = new SdBoardDouble();
        using var device = board.ConnectDevice();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = device.RunExclusiveAsync(async _ =>
        {
            entered.SetResult();
            await release.Task;
            device.Send(ScpiMessageProducer.EnableStorageSd);
        });
        await entered.Task.WaitAsync(SdBoardDouble.Bound);

        device.StartStreaming();
        Assert.Empty(board.Commands);
        release.SetResult();
        await operation.WaitAsync(SdBoardDouble.Bound);
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.Equal(
            ["SYSTem:STORage:SD:ENAble 1", "SYSTem:STORage:SD:ENAble 0", "SYSTem:StartStreamData 100"],
            board.Commands);
    }

    [Fact]
    public async Task StartStreaming_AfterTheCallerSelectedUsbAndSd_StreamsToBoth()
    {
        var board = new SdBoardDouble();
        using var device = board.ConnectDevice();
        device.Send(ScpiMessageProducer.EnableStorageSd);
        device.Send(ScpiMessageProducer.SetStreamInterface(StreamInterface.All));

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.NewLog, board.Card);
        Assert.Equal(StreamInterface.All, board.Interface);
        Assert.DoesNotContain("SYSTem:STORage:SD:ENAble 0", board.Commands);
    }

    [Fact]
    public async Task StartStreaming_AfterTheCallerWentBackToUsb_KeepsTheRecording()
    {
        var board = new SdBoardDouble();
        using var device = board.ConnectDevice();
        device.Send(ScpiMessageProducer.EnableStorageSd);
        device.Send(ScpiMessageProducer.SetStreamInterface(StreamInterface.All));
        device.Send(ScpiMessageProducer.SetStreamInterface(StreamInterface.Usb));

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.Recording, board.Card);
    }

    [Fact]
    public async Task StartStreaming_AfterAReconnect_DoesNotTrustTheInterfaceOfTheOldConnection()
    {
        var board = new SdBoardDouble();
        using var device = board.ConnectDevice();
        device.Send(ScpiMessageProducer.EnableStorageSd);
        device.Send(ScpiMessageProducer.SetStreamInterface(StreamInterface.All));
        await board.Received("SYSTem:STReam:INTerface 3");
        device.Disconnect();
        device.Connect();

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.Recording, board.Card);
    }

    [Fact]
    public async Task StartStreaming_AfterARawStopOfASdLogThatCoreStarted_KeepsTheRecording()
    {
        // The raw stop ends the log and restores nothing, so the board is left on SD logging. Core
        // selected the card for that log; the caller did not ask for it on this stream.
        var board = new SdBoardDouble();
        using var device = board.ConnectDevice();
        await device.StartSdCardLoggingAsync(FileName).WaitAsync(SdBoardDouble.Bound);
        await board.Received("SYSTem:StartStreamData");
        Assert.Equal(SdBoardDouble.NewLog, board.Card);
        device.Send(ScpiMessageProducer.StopStreaming);
        await board.Received("SYSTem:StopStreamData");
        board.Card = SdBoardDouble.Recording;

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData", times: 2);

        Assert.Equal(SdBoardDouble.Recording, board.Card);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_StillWritesTheCard()
    {
        var board = new SdBoardDouble();
        using var device = board.ConnectDevice();

        await device.StartSdCardLoggingAsync(FileName).WaitAsync(SdBoardDouble.Bound);
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.NewLog, board.Card);
        Assert.Equal(StreamInterface.SdCard, board.Interface);
        Assert.DoesNotContain("SYSTem:STORage:SD:ENAble 0", board.Commands);
    }

    [Fact]
    public async Task StartStreaming_OverWifi_SendsNoSdCommand()
    {
        var board = new SdBoardDouble { IsUsbConnection = false, Interface = StreamInterface.Wifi, SdEnabled = true };
        using var device = board.ConnectDevice();

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(["SYSTem:StartStreamData 100"], board.Commands);
        Assert.Equal(SdBoardDouble.Recording, board.Card);
    }

    #endregion

    #region Connect

    [Fact]
    public async Task InitializeAsync_OverUsb_SwitchesSdLoggingOffRightAfterTheStop()
    {
        var board = new SdBoardDouble { SdEnabled = true, IsStreaming = true };
        using var device = board.ConnectDevice();

        // The double does not answer the status request, so the connect fails; only what it sends
        // first is looked at.
        _ = await Record.ExceptionAsync(() => device.InitializeAsync(TimeSpan.FromMilliseconds(50)).WaitAsync(SdBoardDouble.Bound));

        Assert.False(board.SdEnabled);
        var commands = board.Commands;
        Assert.Equal(["SYSTem:StopStreamData", "SYSTem:STORage:SD:ENAble 0"], commands.Take(2));

        // Ahead of the error-queue drain, so that a refusal cannot fail the connect. And one
        // command, so that the connect costs no more round trips.
        Assert.Equal(1, commands.Count(command => command.Contains(":SD:", StringComparison.Ordinal)));
        Assert.True(commands.ToList().IndexOf("SYSTem:ERRor?") > 1);
    }

    [Fact]
    public async Task InitializeAsync_OverWifi_SendsNoSdCommand()
    {
        var board = new SdBoardDouble { IsUsbConnection = false, SdEnabled = true };
        using var device = board.ConnectDevice();

        _ = await Record.ExceptionAsync(() => device.InitializeAsync(TimeSpan.FromMilliseconds(50)).WaitAsync(SdBoardDouble.Bound));

        Assert.Contains("SYSTem:StopStreamData", board.Commands);
        Assert.DoesNotContain(board.Commands, command => command.Contains(":SD:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InitializeAsync_WhenObserving_LeavesSdLoggingAlone()
    {
        var board = new SdBoardDouble { SdEnabled = true, IsStreaming = true };
        using var device = board.ConnectDevice();
        device.PreserveActiveStream = true;

        _ = await Record.ExceptionAsync(() => device.InitializeAsync(TimeSpan.FromMilliseconds(50)).WaitAsync(SdBoardDouble.Bound));

        Assert.True(board.SdEnabled);
        Assert.True(board.IsStreaming);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTheConnectionIsLost_SendsNothingAndTheNextConnectSwitchesSdOff()
    {
        var board = new SdBoardDouble();
        using var device = board.ConnectDevice();
        var download = device.DownloadSdCardFileAsync(FileName, new MemoryStream());
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(1000);
        board.Drop();
        await Assert.ThrowsAsync<SdCardTransferStalledException>(() => download.WaitAsync(SdBoardDouble.Bound));
        device.Disconnect();
        Assert.True(board.SdEnabled);
        Assert.DoesNotContain("SYSTem:STORage:SD:ENAble 0", board.Commands);

        board.EndFile();
        device.Connect();
        _ = await Record.ExceptionAsync(() => device.InitializeAsync(TimeSpan.FromMilliseconds(50)).WaitAsync(SdBoardDouble.Bound));

        Assert.False(board.SdEnabled);
    }

    [Fact]
    public async Task StartStreaming_AfterACancelledDownloadAndAReconnect_KeepsTheRecording()
    {
        // The board is still sending the file at the reconnect, so it refuses what the connect sends.
        var board = new SdBoardDouble();
        using var device = board.ConnectDevice();
        using var cancel = new CancellationTokenSource();
        var download = device.DownloadSdCardFileAsync(FileName, new MemoryStream(), null, cancel.Token);
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(1000);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(SdBoardDouble.Bound));
        device.Disconnect();
        device.Connect();
        _ = await Record.ExceptionAsync(() => device.InitializeAsync(TimeSpan.FromMilliseconds(50)).WaitAsync(SdBoardDouble.Bound));
        Assert.True(board.SdEnabled);
        board.EndFile();
        device.Disconnect();
        device.Connect();

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.False(board.SdEnabled);
    }

    #endregion
}
