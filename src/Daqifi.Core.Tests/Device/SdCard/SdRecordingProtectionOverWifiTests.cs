using Daqifi.Core.Communication;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static Daqifi.Core.Tests.Device.SdCard.SdDownloadTestSupport;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// The rules of <see cref="SdRecordingProtectionTests"/> for a live stream start over WiFi.
/// </summary>
public class SdRecordingProtectionOverWifiTests
{
    [Theory]
    [InlineData("3.9.1", StreamInterface.Usb)]
    [InlineData("3.9.1", StreamInterface.Wifi)]
    [InlineData("3.9.1", StreamInterface.SdCard)]
    [InlineData("3.9.1", StreamInterface.All)]
    [InlineData("3.10.0", StreamInterface.Usb)]
    [InlineData("3.10.0", StreamInterface.Wifi)]
    [InlineData("3.10.0", StreamInterface.SdCard)]
    [InlineData("3.10.0", StreamInterface.All)]
    public async Task StartStreaming_OverWifiOnABoardLeftWithSdLoggingOn_StreamsAndKeepsTheRecording(
        string firmware, StreamInterface left)
    {
        var board = new SdBoardDouble { IsUsbConnection = false, Firmware = firmware };
        using var device = await board.ConnectInitializedDeviceAsync();
        board.SdEnabled = true;
        board.Interface = left;

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.True(board.IsStreaming);
        Assert.False(board.SdEnabled);
        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.Equal(
            [
                "SYSTem:STReam:FORmat 0",
                "ENAble:VOLTage:DC 0",
                "SYSTem:STReam:INTerface 0",
                "SYSTem:STORage:SD:ENAble 0",
                "SYSTem:StartStreamData 100",
            ],
            board.Commands);
        Assert.Equal(0, board.QueuedErrors);
    }

    [Theory]
    [InlineData("3.9.1")]
    [InlineData("3.10.0")]
    public async Task StartStreamingAsync_OverWifiOnABoardLeftWithSdLoggingOn_IsConfirmedAndAsksNothingAboutTheCard(string firmware)
    {
        var board = new SdBoardDouble { IsUsbConnection = false, Firmware = firmware };
        using var device = await board.ConnectInitializedDeviceAsync();
        board.SdEnabled = true;

        await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.True(device.IsStreaming);
        Assert.True(board.IsStreaming);

        // The start does not wait for an answer about the card: that would delay every start.
        var commands = board.Commands.ToList();
        Assert.Equal("SYSTem:STORage:SD:ENAble 0", commands[commands.FindIndex(IsStart) - 1]);
        Assert.DoesNotContain("SYSTem:STORage:SD:ENAble?", board.Commands);
    }

    [Theory]
    [InlineData("3.9.1", StreamInterface.SdCard)]
    [InlineData("3.9.1", StreamInterface.All)]
    [InlineData("3.10.0", StreamInterface.SdCard)]
    [InlineData("3.10.0", StreamInterface.All)]
    public async Task StartStreaming_OverWifiAfterTheCallerSelectedTheCard_WritesTheCard(
        string firmware, StreamInterface selected)
    {
        var board = new SdBoardDouble { IsUsbConnection = false, Firmware = firmware };
        using var device = await board.ConnectInitializedDeviceAsync();
        device.Send(ScpiMessageProducer.EnableStorageSd);
        device.Send(ScpiMessageProducer.SetStreamInterface(selected));

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.NewLog, board.Card);
        Assert.Equal(selected, board.Interface);
        Assert.DoesNotContain("SYSTem:STORage:SD:ENAble 0", board.Commands);
    }

    [Fact]
    public async Task StartStreamingAsync_OverWifiWhileTheCardIsBusy_ReportsTheRefusalAndTheNextStartWorks()
    {
        // The board refuses to switch the card off, and then the start, because the card is on.
        var board = new SdBoardDouble
        {
            IsUsbConnection = false, Firmware = "3.10.0", EndsFileAfterRefusal = true,
        };
        using var device = await board.ConnectInitializedDeviceAsync();
        board.SdEnabled = true;
        board.BeginFile();

        var failure = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound));

        Assert.Equal(-221, failure.ErrorCode);
        Assert.False(device.IsStreaming);
        Assert.False(board.IsStreaming);

        await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.True(board.IsStreaming);
        Assert.Equal(SdBoardDouble.Recording, board.Card);
    }

    [Theory]
    [InlineData("3.9.1", true)]
    [InlineData("3.10.0", false)]
    public async Task StartStreamingAsync_OverWifiWhenOnlyTheSwitchOffIsRefused_IsConfirmed(string firmware, bool sdEnabled)
    {
        // Its error is the only one in the queue, and is not the start's.
        var board = new SdBoardDouble
        {
            IsUsbConnection = false, Firmware = firmware, EndsFileAfterRefusal = true, SdEnabled = sdEnabled,
        };
        using var device = await board.ConnectInitializedDeviceAsync();
        // One ahead of the start, and one behind it.
        board.StreamingStateAnswers = 2;
        board.BeginFile();

        await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);

        // One answer is enough: each further question costs samples.
        Assert.Single(
            board.Commands.SkipWhile(command => !command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal)),
            "SYSTem:StreamData?");
        Assert.Equal(1, board.Refusals);
        Assert.True(device.IsStreaming);
        Assert.True(board.IsStreaming);
    }

    [Theory]
    [InlineData("3.9.1", StreamInterface.SdCard, false)]
    [InlineData("3.9.1", StreamInterface.SdCard, true)]
    [InlineData("3.9.1", StreamInterface.All, false)]
    [InlineData("3.9.1", StreamInterface.All, true)]
    [InlineData("3.10.0", StreamInterface.SdCard, false)]
    [InlineData("3.10.0", StreamInterface.SdCard, true)]
    [InlineData("3.10.0", StreamInterface.All, false)]
    [InlineData("3.10.0", StreamInterface.All, true)]
    public async Task StartStreaming_OverWifiWhenTheCardGetsFreeAfterItsRefusal_KeepsTheRecording(
        string firmware, StreamInterface left, bool confirmed)
    {
        // SD logging stays on, and so would an interface that was left on the card.
        var board = new SdBoardDouble { IsUsbConnection = false, Firmware = firmware, EndsFileAfterRefusal = true };
        using var device = await board.ConnectInitializedDeviceAsync();
        board.SdEnabled = true;
        board.Interface = left;
        board.BeginFile();

        if (!confirmed)
        {
            device.StartStreaming();
        }
        else if (firmware == "3.9.1")
        {
            await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);
        }
        else
        {
            await Assert.ThrowsAsync<DeviceCommandFailedException>(
                () => device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound));
        }

        await board.Received("SYSTem:StartStreamData");
        Assert.Equal(1, board.Refusals);
        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.Equal(firmware == "3.9.1", board.IsStreaming);
    }

    [Fact]
    public async Task StartStreamingAsync_OverWifiWhenOnlyTheSwitchOffIsRefusedAndNoStateComes_CanStillBeStopped()
    {
        var board = new SdBoardDouble { IsUsbConnection = false, Firmware = "3.9.1", EndsFileAfterRefusal = true };
        using var device = await board.ConnectInitializedDeviceAsync();
        board.SdEnabled = true;
        // The question ahead of the start is answered, and none behind it.
        board.StreamingStateAnswers = 1;
        board.BeginFile();

        // Nobody said whether the error was the start's, so it is not reported as a refusal.
        var exception = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound));

        Assert.Null(exception.ErrorCode);
        Assert.True(board.IsStreaming);
        Assert.True(device.IsStreaming);

        device.StopStreaming();

        await board.Received("SYSTem:StopStreamData");
        Assert.False(board.IsStreaming);
    }

    [Fact]
    public async Task StartStreamingAsync_OverWifiWhenTheCardStaysBusy_Throws()
    {
        var board = new SdBoardDouble { IsUsbConnection = false, Firmware = "3.9.1", SdEnabled = true };
        using var device = await board.ConnectInitializedDeviceAsync();
        board.BeginFile();

        var failure = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound));

        Assert.Equal(-200, failure.ErrorCode);
        Assert.False(device.IsStreaming);
    }
}
