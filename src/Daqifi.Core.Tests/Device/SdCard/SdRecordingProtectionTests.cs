using Daqifi.Core.Communication;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.SdCard;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// A live stream does not write over the last recording on the SD card, and starts although the board
/// was left with SD logging on.
/// </summary>
public class SdRecordingProtectionTests
{
    private const string FileName = "log.bin";

    [Theory]
    [InlineData(StreamInterface.Usb)]
    [InlineData(StreamInterface.SdCard)]
    [InlineData(StreamInterface.All)]
    public async Task StartStreaming_OnABoardLeftWithSdLoggingOn_KeepsTheRecording(StreamInterface left)
    {
        // As another program can leave it after the connect. Core sent nothing that says so.
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        board.SdEnabled = true;
        board.Interface = left;

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.False(board.SdEnabled);
        Assert.Equal(StreamInterface.Usb, board.Interface);
        Assert.Equal(
            [
                "ENAble:VOLTage:DC 0",
                "SYSTem:STORage:SD:ENAble 0",
                "SYSTem:StartStreamData 100",
            ],
            board.Commands);
    }

    [Fact]
    public async Task StartStreaming_EachTime_SwitchesSdLoggingOff()
    {
        // Another program can switch it on between two streams of this one.
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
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
        using var device = await board.ConnectInitializedDeviceAsync();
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
            [
                "SYSTem:STORage:SD:ENAble 1",
                "ENAble:VOLTage:DC 0",
                "SYSTem:STORage:SD:ENAble 0",
                "SYSTem:StartStreamData 100",
            ],
            board.Commands);
    }

    [Fact]
    public async Task StartStreaming_AfterTheCallerSelectedUsbAndSd_StreamsToBoth()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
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
        using var device = await board.ConnectInitializedDeviceAsync();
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
        using var device = await board.ConnectInitializedDeviceAsync();
        device.Send(ScpiMessageProducer.EnableStorageSd);
        device.Send(ScpiMessageProducer.SetStreamInterface(StreamInterface.All));
        await board.Received("SYSTem:STReam:INTerface 3");
        device.Disconnect();
        device.Connect();

        await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.Recording, board.Card);
    }

    [Fact]
    public async Task StartStreaming_AfterARawStopOfASdLogThatCoreStarted_KeepsTheRecording()
    {
        // The raw stop ends the log and restores nothing, so the board is left on SD logging. Core
        // selected the card for that log; the caller did not ask for it on this stream.
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        await device.StartSdCardLoggingAsync("new.bin").WaitAsync(SdBoardDouble.Bound);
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
    public async Task StartSdCardLoggingAsync_WhenTheBoardRefusesTheFileName_KeepsTheLastRecording()
    {
        var board = new SdBoardDouble { FindsCard = false };
        using var device = await board.ConnectInitializedDeviceAsync();

        await Assert.ThrowsAsync<SdCardLogStartRefusedException>(
            () => device.StartSdCardLoggingAsync("new.bin").WaitAsync(SdBoardDouble.Bound));

        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.DoesNotContain(board.Commands, command => command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal));
        // The first one is from the listing before the start, the second from the cleanup after it.
        await board.Received("SYSTem:COMMunicate:LAN:ENAbled 1", times: 2);
        Assert.False(board.SdEnabled);
        Assert.False(board.IsStreaming);
        Assert.False(device.IsLoggingToSdCard);
        Assert.Equal(StreamInterface.Usb, board.Interface);
        Assert.Equal(0, board.QueuedErrors);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_AskedToReplaceTheFile_WritesOverIt()
    {
        // Firmware before 3.10.0 refuses the overwrite argument, so the plain command goes out.
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();

        await device.StartSdCardLoggingAsync(FileName, SdCardLogFormat.Protobuf, overwrite: true, CancellationToken.None).WaitAsync(SdBoardDouble.Bound);
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.NewLog, board.Card);
        Assert.Equal(StreamInterface.SdCard, board.Interface);
        Assert.DoesNotContain("SYSTem:STORage:SD:ENAble 0", board.Commands);
        Assert.Contains($"SYSTem:STORage:SD:FILE \"{FileName}\"", board.Commands);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_WithTheNameOfAFileOnTheCard_IsRefusedAndKeepsTheFile()
    {
        // #1130: firmware before 3.10.0 empties the file when the log starts, and says nothing.
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();

        var refused = await Assert.ThrowsAsync<SdCardLogStartRefusedException>(
            () => device.StartSdCardLoggingAsync(FileName).WaitAsync(SdBoardDouble.Bound));

        Assert.Equal(FileName, refused.FileName);
        Assert.EndsWith(FileName, refused.ExistingFile, StringComparison.Ordinal);
        Assert.Contains("already on the SD card", refused.Message, StringComparison.Ordinal);
        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.DoesNotContain(board.Commands, command => command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal));
        Assert.False(device.IsLoggingToSdCard);
    }

    [Fact]
    public async Task StartStreaming_AfterUsbAndSdWereSelectedAndTheCardSwitchedOff_KeepsTheRecording()
    {
        // The board goes back to USB with the card, so a later SD operation does not mean both.
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        device.PrepareSdInterface();
        device.Send(ScpiMessageProducer.SetStreamInterface(StreamInterface.All));
        device.StartStreaming();
        device.StopStreaming();
        device.PrepareWifiInterface();
        await board.Received("SYSTem:COMMunicate:LAN:ENAbled 1");
        board.Card = SdBoardDouble.Recording;
        device.PrepareSdInterface();

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData", times: 2);

        Assert.Equal(SdBoardDouble.Recording, board.Card);
    }

    [Fact]
    public async Task InitializeAsync_OverUsb_SwitchesSdLoggingOffBeforeItReadsTheErrorQueue()
    {
        var board = new SdBoardDouble { SdEnabled = true, IsStreaming = true };
        using var device = board.ConnectDevice();

        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.False(board.SdEnabled);
        var commands = board.Commands;

        // Ahead of the error-queue drain, so that a refusal cannot fail the connect.
        Assert.Equal(
            ["SYSTem:StopStreamData", "SYSTem:STORage:SD:ENAble 0", "SYSTem:STORage:SD:ENAble?", "SYSTem:ERRor?"],
            commands.Take(4));
        Assert.Equal(2, commands.Count(command => command.Contains(":SD:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task InitializeAsync_OverWifi_SendsNoSdCommand()
    {
        var board = new SdBoardDouble { IsUsbConnection = false, SdEnabled = true };
        using var device = board.ConnectDevice();

        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.Contains("SYSTem:StopStreamData", board.Commands);
        Assert.DoesNotContain(board.Commands, command => command.Contains(":SD:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InitializeAsync_WhenObserving_LeavesSdLoggingAlone()
    {
        var board = new SdBoardDouble { SdEnabled = true, IsStreaming = true };
        using var device = board.ConnectDevice();
        device.PreserveActiveStream = true;

        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);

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
        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.False(board.SdEnabled);
    }
}
