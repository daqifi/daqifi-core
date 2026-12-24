using Daqifi.Core.Communication;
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
/// The board has one stream, and it obeys a stop from any connection. An operation on the card must
/// not end the stream or the recording of another client.
/// </summary>
public class SdOtherClientRecordingTests
{
    public static TheoryData<string, StreamInterface, bool> OperationsWhileAnotherClientHasTheBoard()
    {
        var data = new TheoryData<string, StreamInterface, bool>();
        foreach (var operation in new[] { "list", "storage", "download", "delete", "format" })
        {
            data.Add(operation, StreamInterface.Wifi, true);
            data.Add(operation, StreamInterface.SdCard, true);
            data.Add(operation, StreamInterface.Usb, false);
            data.Add(operation, StreamInterface.SdCard, false);
        }

        // Over USB only: a log cannot be started over WiFi.
        data.Add("log", StreamInterface.Wifi, true);
        data.Add("log", StreamInterface.SdCard, true);
        return data;
    }

    [Theory]
    [MemberData(nameof(OperationsWhileAnotherClientHasTheBoard))]
    public async Task AnOperationOnTheCard_WhileAnotherClientHasTheBoard_IsRefusedAndTheirStreamGoesOn(
        string operation, StreamInterface theirStreamGoesTo, bool overUsb)
    {
        var board = new SdBoardDouble { IsUsbConnection = overUsb, Firmware = "3.10.1" };
        using var device = await board.ConnectInitializedDeviceAsync();
        board.IsStreaming = true;
        board.Interface = theirStreamGoesTo;

        var error = await Record.ExceptionAsync(() => RunAsync(device, operation).WaitAsync(SdBoardDouble.Bound));

        Assert.DoesNotContain("SYSTem:StopStreamData", board.Commands);
        Assert.True(board.IsStreaming);
        Assert.All(board.Commands, command => Assert.EndsWith("?", command));
        Assert.IsType<SdCardInUseByOtherClientException>(error);
        Assert.False(device.IsStreaming);
    }

    /// <summary>The way to take the board over: the operation is refused, but a stop is not.</summary>
    [Fact]
    public async Task AnOperationOnTheCard_AfterTheCallerStoppedTheStreamOfTheOtherClient_Works()
    {
        var board = new SdBoardDouble { Firmware = "3.10.1" };
        using var device = await board.ConnectInitializedDeviceAsync();
        board.IsStreaming = true;
        board.Interface = StreamInterface.Wifi;
        await Assert.ThrowsAsync<SdCardInUseByOtherClientException>(() => device.GetSdCardFilesAsync());

        await device.StopStreamingAsync().WaitAsync(SdBoardDouble.Bound);
        var files = await device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.Single(files);
    }

    /// <summary>
    /// Issue #118: a stream comes to this connection, and the device object does not know of it. Only
    /// this program can have that stream, so the operation stops it and works.
    /// </summary>
    [Theory]
    [InlineData(true, StreamInterface.Usb)]
    [InlineData(false, StreamInterface.Wifi)]
    public async Task AnOperationOnTheCard_WhileAForgottenStreamComesToThisConnection_StopsIt(
        bool overUsb, StreamInterface streamsTo)
    {
        var board = new SdBoardDouble { IsUsbConnection = overUsb, Firmware = "3.10.1" };
        using var device = await board.ConnectInitializedDeviceAsync();
        board.IsStreaming = true;
        board.Interface = streamsTo;

        var files = await device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.Single(files);
        Assert.Contains("SYSTem:StopStreamData", board.Commands);
        Assert.False(board.IsStreaming);
    }

    /// <summary>The frames of such a stream can hide each answer, or never let the question end.</summary>
    [Theory]
    [InlineData(false, DeviceStreamOwner.Unknown)]
    [InlineData(true, DeviceStreamOwner.ThisConnection)]
    public async Task AnOperationOnTheCard_WhileTheAnswerCannotBeRead_StopsTheStream(
        bool framesWithoutAPause, DeviceStreamOwner expected)
    {
        var board = new SdBoardDouble { Firmware = "3.10.1", StreamingStateAnswers = 0 };
        using var device = await board.ConnectInitializedDeviceAsync();
        board.IsStreaming = true;
        using var ended = new CancellationTokenSource();
        var frames = Task.Run(async () =>
        {
            while (framesWithoutAPause && board.IsStreaming && !ended.IsCancellationRequested)
            {
                // The byte 10 in a frame is a line break to a text reader.
                board.SendSamples(value: 10, count: 1);
                await Task.Delay(20);
            }
        });

        try
        {
            Assert.Equal(expected, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
            var files = await device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound);

            Assert.Single(files);
            Assert.Contains("SYSTem:StopStreamData", board.Commands);
        }
        finally
        {
            await ended.CancelAsync();
            await frames.WaitAsync(SdBoardDouble.Bound);
        }
    }

    [Theory]
    [InlineData(false, StreamInterface.SdCard, true, DeviceStreamOwner.None)]
    [InlineData(true, StreamInterface.Usb, true, DeviceStreamOwner.ThisConnection)]
    [InlineData(true, StreamInterface.Wifi, true, DeviceStreamOwner.OtherClient)]
    [InlineData(true, StreamInterface.SdCard, true, DeviceStreamOwner.OtherClient)]
    [InlineData(true, StreamInterface.All, true, DeviceStreamOwner.OtherClient)]
    [InlineData(true, StreamInterface.Usb, false, DeviceStreamOwner.OtherClient)]
    public async Task GetStreamOwnerAsync_OnlyAsks(
        bool isStreaming, StreamInterface streamsTo, bool saysWhere, DeviceStreamOwner expected)
    {
        var board = new SdBoardDouble { AnswersStreamInterface = saysWhere };
        using var device = await board.ConnectInitializedDeviceAsync();
        board.IsStreaming = isStreaming;
        board.Interface = streamsTo;

        Assert.Equal(expected, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));

        Assert.All(board.Commands, command => Assert.EndsWith("?", command));
    }

    [Fact]
    public async Task GetStreamOwnerAsync_DuringTheStreamOfThisObject_SendsNothing()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");
        var sent = board.Commands.Count;

        Assert.Equal(DeviceStreamOwner.ThisConnection, await device.GetStreamOwnerAsync());

        Assert.Equal(sent, board.Commands.Count);
    }

    private static Task RunAsync(SdBoardDevice device, string operation) => operation switch
    {
        "list" => device.GetSdCardFilesAsync(),
        "storage" => device.GetSdCardStorageAsync(),
        "download" => device.DownloadSdCardFileAsync("log.bin", new MemoryStream()),
        "delete" => device.DeleteSdCardFileAsync("log.bin"),
        "format" => device.FormatSdCardAsync(),
        "log" => device.StartSdCardLoggingAsync("new.bin"),
        _ => throw new ArgumentOutOfRangeException(nameof(operation)),
    };
}
