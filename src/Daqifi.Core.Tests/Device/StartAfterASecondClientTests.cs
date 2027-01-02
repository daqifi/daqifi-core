using Daqifi.Core.Channel;
using Daqifi.Core.Communication;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Core.Tests.Device.SdCard;
using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// A second client on the board can change its channels, stream format and stream interface, and
/// this connection is not told. A frame has values and no channel numbers, so a start has to set
/// what Core reads the frames by.
/// </summary>
public class StartAfterASecondClientTests
{
    private static IChannel ChannelOf(DaqifiStreamingDevice device, ChannelType type, int number) =>
        device.Channels.First(channel => channel.Type == type && channel.ChannelNumber == number);

    private static async Task<SdBoardDevice> ConnectWithAnalog0AndDigital0Async(SdBoardDouble board)
    {
        var device = await board.ConnectInitializedDeviceAsync();
        device.EnableChannels([ChannelOf(device, ChannelType.Analog, 0), ChannelOf(device, ChannelType.Digital, 0)]);
        await board.Received("DIO:PORt:ENAble 1");
        return device;
    }

    private static string[] CommandsFrom(SdBoardDouble board, int first) => board.Commands.Skip(first).ToArray();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartStreaming_AfterASecondClientChangedTheChannels_StreamsTheChannelsOfThisConnection(bool usb)
    {
        var board = new SdBoardDouble { IsUsbConnection = usb, Firmware = "3.9.0" };
        using var device = await ConnectWithAnalog0AndDigital0Async(board);
        board.AnalogMask = 0b10;
        board.DigitalEnabled = false;

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.True(board.IsStreaming);
        Assert.Equal(0b01u, board.AnalogMask);
        Assert.True(board.DigitalEnabled);
    }

    [Theory]
    [InlineData("3.5.0")]
    [InlineData("3.8.0")]
    [InlineData("3.9.0")]
    [InlineData("3.10.0")]
    public async Task StartStreaming_WhileASecondClientStreams_LeavesThatStreamAsItIs(string firmware)
    {
        var board = new SdBoardDouble { Firmware = firmware };
        using var device = await ConnectWithAnalog0AndDigital0Async(board);
        board.AnalogMask = 0b10;
        board.DigitalEnabled = false;
        board.Format = 1;
        board.Interface = StreamInterface.Wifi;
        board.IsStreaming = true;

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.DoesNotContain("SYSTem:StopStreamData", board.Commands);
        Assert.True(board.IsStreaming);
        Assert.Equal(0b10u, board.AnalogMask);
        Assert.False(board.DigitalEnabled);
        Assert.Equal(1, board.Format);
        Assert.Equal(StreamInterface.Wifi, board.Interface);
    }

    [Theory]
    [InlineData(true, "3.5.0")]
    [InlineData(true, "3.8.0")]
    [InlineData(true, "3.9.0")]
    [InlineData(true, "3.10.0")]
    [InlineData(false, "3.9.0")]
    [InlineData(false, "3.10.0")]
    public async Task StartStreaming_WhileASecondClientLogsToTheCard_LeavesThatLogAsItIs(bool usb, string firmware)
    {
        var board = new SdBoardDouble { IsUsbConnection = usb, Firmware = firmware };
        using var device = await ConnectWithAnalog0AndDigital0Async(board);
        LogForASecondClient(board);

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.DoesNotContain("SYSTem:StopStreamData", board.Commands);
        AssertTheSecondClientStillLogs(board);
    }

    /// <summary>The board says that it records. The stop of a stream that never came must not end that.</summary>
    [Theory]
    [InlineData(true, "3.5.0")]
    [InlineData(true, "3.10.0")]
    [InlineData(false, "3.10.0")]
    public async Task StopStreaming_BeforeTheFirstFrameWhileASecondClientLogsToTheCard_LeavesTheLogAlone(
        bool usb, string firmware)
    {
        var board = new SdBoardDouble { IsUsbConnection = usb, Firmware = firmware };
        using var device = await ConnectWithAnalog0AndDigital0Async(board);
        LogForASecondClient(board);
        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        device.StopStreaming();
        device.Disconnect();

        Assert.DoesNotContain("SYSTem:StopStreamData", board.Commands);
        Assert.False(device.IsStreaming);
        AssertTheSecondClientStillLogs(board);
    }

    [Theory]
    [InlineData(true, "3.5.0")]
    [InlineData(true, "3.10.0")]
    [InlineData(false, "3.10.0")]
    public async Task StartStreamingAsync_WhileASecondClientLogsToTheCard_SaysSo(bool usb, string firmware)
    {
        var board = new SdBoardDouble { IsUsbConnection = usb, Firmware = firmware };
        using var device = await ConnectWithAnalog0AndDigital0Async(board);
        LogForASecondClient(board);

        var failure = await Assert.ThrowsAnyAsync<DeviceCommandFailedException>(
            () => device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound));

        Assert.IsType<DeviceInUseByOtherClientException>(failure);
        Assert.False(device.IsStreaming);
        Assert.Equal(0, board.QueuedErrors);
        AssertTheSecondClientStillLogs(board);
    }

    [Theory]
    [InlineData("3.5.0")]
    [InlineData("3.10.0")]
    public async Task StartStreamingAsync_OverUsbWhileASecondClientStreamsOverWifi_SaysSo(string firmware)
    {
        var board = new SdBoardDouble { Firmware = firmware };
        using var device = await ConnectWithAnalog0AndDigital0Async(board);
        board.AnalogMask = 0b10;
        board.Interface = StreamInterface.Wifi;
        board.IsStreaming = true;

        var failure = await Assert.ThrowsAnyAsync<DeviceCommandFailedException>(
            () => device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound));

        Assert.IsType<DeviceInUseByOtherClientException>(failure);
        Assert.False(device.IsStreaming);
        Assert.True(board.IsStreaming);
        Assert.DoesNotContain("SYSTem:StopStreamData", board.Commands);
    }

    private static void LogForASecondClient(SdBoardDouble board)
    {
        board.AnalogMask = 0b10;
        board.DigitalEnabled = false;
        board.Format = 2;
        board.SdEnabled = true;
        board.Interface = StreamInterface.SdCard;
        board.IsStreaming = true;
        board.SaysWhoStreams = true;
    }

    private static void AssertTheSecondClientStillLogs(SdBoardDouble board)
    {
        Assert.True(board.IsStreaming);
        Assert.True(board.SdEnabled);
        Assert.Equal(StreamInterface.SdCard, board.Interface);
        Assert.Equal(2, board.Format);
        Assert.Equal(0b10u, board.AnalogMask);
        Assert.False(board.DigitalEnabled);
        Assert.Equal(SdBoardDouble.Recording, board.Card);
    }

    [Fact]
    public async Task StartStreaming_OverUsbAfterASecondClientStreamedOverWifi_StreamsProtobufToUsb()
    {
        var board = new SdBoardDouble { Firmware = "3.9.0" };
        using var device = await ConnectWithAnalog0AndDigital0Async(board);
        board.Format = 1;
        board.Interface = StreamInterface.Wifi;

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(0, board.Format);
        Assert.Equal(StreamInterface.Usb, board.Interface);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_AfterASecondClientChangedTheChannels_RecordsTheChannelsItReports()
    {
        var board = new SdBoardDouble();
        using var device = await ConnectWithAnalog0AndDigital0Async(board);
        board.AnalogMask = 0b10;

        var recording = await device.StartSdCardLoggingAsync("new.bin").WaitAsync(SdBoardDouble.Bound);

        Assert.True(board.IsStreaming);
        Assert.Equal([0], recording.AnalogChannelNumbers);
        Assert.Equal(0b01u, board.AnalogMask);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartStreaming_SendsTheseCommands(bool usb)
    {
        var board = new SdBoardDouble { IsUsbConnection = usb, Firmware = "3.9.0" };
        using var device = await ConnectWithAnalog0AndDigital0Async(board);
        var before = board.Commands.Count;

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(
            [
                "SYSTem:STReam:FORmat 0",
                "ENAble:VOLTage:DC 1",
                "DIO:PORt:ENAble 1",
                "SYSTem:STReam:INTerface 0",
                "SYSTem:STORage:SD:ENAble 0",
                "SYSTem:StartStreamData 100",
            ],
            CommandsFrom(board, before));
    }

    [Fact]
    public async Task StartStreaming_OnFirmwareThatTakesSettingsDuringAStream_SendsOnlyTheAnalogInputs()
    {
        var board = new SdBoardDouble { Firmware = "3.8.0" };
        using var device = await ConnectWithAnalog0AndDigital0Async(board);
        var before = board.Commands.Count;

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(
            ["ENAble:VOLTage:DC 1", "SYSTem:STORage:SD:ENAble 0", "SYSTem:StartStreamData 100"],
            CommandsFrom(board, before));
    }

    [Fact]
    public async Task StartStreaming_WithOnlyADigitalChannel_SwitchesTheAnalogInputsOff()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        device.EnableChannel(ChannelOf(device, ChannelType.Digital, 0));
        await board.Received("DIO:PORt:ENAble 1");
        board.AnalogMask = 0b11;

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(0u, board.AnalogMask);
        Assert.True(board.DigitalEnabled);
    }

    [Fact]
    public async Task StartStreaming_AfterTheCallerSelectedTheCard_KeepsTheFormatAndTheInterfaceOfTheCaller()
    {
        var board = new SdBoardDouble();
        using var device = await ConnectWithAnalog0AndDigital0Async(board);
        device.Send(ScpiMessageProducer.EnableStorageSd);
        device.Send(ScpiMessageProducer.SetStreamInterface(StreamInterface.All));
        device.Send(ScpiMessageProducer.SetCsvStreamFormat);
        await board.Received("SYSTem:STReam:FORmat 2");
        board.AnalogMask = 0b10;

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(StreamInterface.All, board.Interface);
        Assert.Equal(2, board.Format);
        Assert.Equal(0b01u, board.AnalogMask);
    }

    [Fact]
    public async Task StartStreaming_AfterASecondClientUndidTheCardSetUpOfTheCaller_DoesNotWriteTheCard()
    {
        // The limit that StartStreaming documents. Core does not switch the card on again: the other
        // client can have named a file that has a recording in it.
        var board = new SdBoardDouble();
        using var device = await ConnectWithAnalog0AndDigital0Async(board);
        device.Send(ScpiMessageProducer.EnableStorageSd);
        device.Send(ScpiMessageProducer.SetStreamInterface(StreamInterface.All));
        device.Send(ScpiMessageProducer.SetCsvStreamFormat);
        await board.Received("SYSTem:STReam:FORmat 2");
        board.SdEnabled = false;
        board.Interface = StreamInterface.Usb;
        board.Format = 0;

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.True(board.IsStreaming);
        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.Single(board.Commands, "SYSTem:STORage:SD:ENAble 1");
    }

    [Fact]
    public async Task StartStreaming_OverUsbAfterTheCallerSelectedWifi_StreamsToWifi()
    {
        var board = new SdBoardDouble { Firmware = "3.9.0" };
        using var device = await ConnectWithAnalog0AndDigital0Async(board);
        device.Send(ScpiMessageProducer.SetStreamInterface(StreamInterface.Wifi));
        device.Send(ScpiMessageProducer.DisableStorageSd);
        await board.Received("SYSTem:STReam:INTerface 1");
        await board.Received("SYSTem:STORage:SD:ENAble 0");
        board.Interface = StreamInterface.Usb;

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(StreamInterface.Wifi, board.Interface);
    }

    [Fact]
    public async Task StartStreaming_OnAnObservingConnection_LeavesTheSettingsOfTheOtherSession()
    {
        var board = new SdBoardDouble { IsUsbConnection = false };
        using var device = await ConnectWithAnalog0AndDigital0Async(board);
        device.PreserveActiveStream = true;
        board.AnalogMask = 0b10;
        board.Format = 1;

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(0b10u, board.AnalogMask);
        Assert.Equal(1, board.Format);
    }

    [Fact]
    public async Task StartStreaming_BeforeTheDeviceDescribedItsChannels_LeavesTheChannelsAlone()
    {
        var board = new SdBoardDouble { IsUsbConnection = false, AnalogMask = 0b10 };
        using var device = board.ConnectDevice();

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(0b10u, board.AnalogMask);
    }

    [Fact]
    public async Task StartStreaming_HeldBackBehindAnOperation_SendsTheChannelsWhenItGoesOut()
    {
        var board = new SdBoardDouble();
        using var device = await ConnectWithAnalog0AndDigital0Async(board);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = Task.Run(() => device.RunExclusiveAsync(async _ =>
        {
            running.SetResult();
            await release.Task;
        }));
        await running.Task.WaitAsync(SdBoardDouble.Bound);

        device.EnableChannel(ChannelOf(device, ChannelType.Analog, 1));
        device.StartStreaming();
        board.AnalogMask = 0b10;
        release.SetResult();
        await operation.WaitAsync(SdBoardDouble.Bound);
        await board.Received("SYSTem:StartStreamData");

        var commands = board.Commands.ToList();
        var start = commands.FindIndex(command => command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal));
        Assert.Equal("ENAble:VOLTage:DC 3", commands.Take(start).Last(command => command.StartsWith("ENAble:VOLTage:DC", StringComparison.Ordinal)));
        Assert.Equal(2, commands.Count(command => command == "ENAble:VOLTage:DC 3"));
        Assert.Equal(0b11u, board.AnalogMask);
    }
}
