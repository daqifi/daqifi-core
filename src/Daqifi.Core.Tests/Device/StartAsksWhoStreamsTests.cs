using Daqifi.Core.Channel;
using Daqifi.Core.Communication;
using Daqifi.Core.Device;
using Daqifi.Core.Tests.Device.SdCard;
using Daqifi.Core.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// The board has one stream, and it takes a start during the stream of another client. It then runs
/// that stream again with the channels of the other client, and can send it to this connection. So a
/// confirming start asks first.
/// </summary>
public class StartAsksWhoStreamsTests : StartAsksWhoStreamsTestBase
{
    [Theory]
    [InlineData(false, StreamInterface.Usb, "3.5.0")]
    [InlineData(false, StreamInterface.Usb, "3.10.0")]
    [InlineData(false, StreamInterface.SdCard, "3.10.0")]
    [InlineData(false, StreamInterface.All, "3.10.0")]
    [InlineData(true, StreamInterface.Wifi, "3.5.0")]
    [InlineData(true, StreamInterface.Wifi, "3.10.0")]
    [InlineData(true, StreamInterface.SdCard, "3.10.0")]
    [InlineData(true, StreamInterface.All, "3.10.0")]
    public async Task StartStreamingAsync_WhileAnotherClientHasTheBoard_OnlyAsksAndThrows(
        bool usb, StreamInterface streamsTo, string firmware)
    {
        var board = new SdBoardDouble { IsUsbConnection = usb, Firmware = firmware };
        using var device = await ConnectWithAnalog0Async(board);
        StreamForAnotherClient(board, streamsTo);
        var sent = board.Commands.Count;

        var error = await Record.ExceptionAsync(() => device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound));

        Assert.All(board.Commands.Skip(sent), command => Assert.EndsWith("?", command));
        Assert.Equal(0, board.TakenOverStreams);
        Assert.Equal(OtherClientsRateHz, board.StreamRateHz);
        Assert.True(board.IsStreaming);
        Assert.IsType<DeviceInUseByOtherClientException>(error);
        Assert.False(device.IsStreaming);
    }

    [Fact]
    public async Task StartStreamingAsync_WhenTheBoardGivesNoAnswer_ChangesNothingAndCanBeRepeated()
    {
        var board = new SdBoardDouble { IsUsbConnection = false, StreamingStateAnswers = 0 };
        using var device = await ConnectWithAnalog0Async(board);
        StreamForAnotherClient(board, StreamInterface.Usb);
        var sent = board.Commands.Count;

        var error = await Record.ExceptionAsync(() => device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound));

        Assert.All(board.Commands.Skip(sent), command => Assert.EndsWith("?", command));
        Assert.Contains("Try again", Assert.IsType<DeviceCommandFailedException>(error).Message, StringComparison.Ordinal);

        board.StreamingStateAnswers = int.MaxValue;
        board.IsStreaming = false;
        await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);
        Assert.True(device.IsStreaming);
        Assert.Equal(0b01u, board.AnalogMask);
    }

    /// <summary>A lost stop, for example. No other client can receive this stream, so nobody is locked out.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartStreamingAsync_AfterAStreamWasLeftOnThisConnection_StopsItFirst(bool usb)
    {
        var board = new SdBoardDouble { IsUsbConnection = usb, Firmware = "3.10.0" };
        using var device = await ConnectWithAnalog0Async(board);
        StreamForAnotherClient(board, usb ? StreamInterface.Usb : StreamInterface.Wifi);

        await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.Equal(0, board.TakenOverStreams);
        Assert.Equal(0b01u, board.AnalogMask);
        Assert.True(board.IsStreaming);
    }

    /// <summary>The frames hide the answer, so the start is refused. The two ways out are in the message.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartStreamingAsync_WhenTheFramesOfALeftStreamHideTheAnswer_WorksAfterAConfirmedStop(bool usb)
    {
        var board = new SdBoardDouble { IsUsbConnection = usb, Firmware = "3.10.0" };
        using var device = await ConnectWithAnalog0Async(board);
        var raw = new ConcurrentQueue<int?>();
        device.Channels.First(channel => channel.Type == ChannelType.Analog).SampleReceived +=
            (_, e) => raw.Enqueue(e.Sample.RawValue);
        StreamForAnotherClient(board, usb ? StreamInterface.Usb : StreamInterface.Wifi);
        using var ended = new CancellationTokenSource();
        var frames = Task.Run(async () =>
        {
            while (!ended.IsCancellationRequested)
            {
                if (board.IsStreaming)
                {
                    board.SendSamples(board.AnalogMask == 0b10 ? 1666 : 88, count: 1);
                }

                await Task.Delay(10);
            }
        });

        try
        {
            var refused = await Assert.ThrowsAsync<DeviceCommandFailedException>(
                () => device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound));
            Assert.Contains("disconnect the device and connect it again", refused.Message, StringComparison.Ordinal);
            Assert.True(board.IsStreaming);

            await device.StopStreamingAsync().WaitAsync(SdBoardDouble.Bound);
            await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);
            Assert.True(SpinWait.SpinUntil(() => raw.Count >= 5, SdBoardDouble.Bound), "No samples came.");
        }
        finally
        {
            await ended.CancelAsync();
            await frames.WaitAsync(SdBoardDouble.Bound);
        }

        Assert.Equal(0, board.TakenOverStreams);
        Assert.Equal(0b01u, board.AnalogMask);
        Assert.All(raw, value => Assert.Equal(88, value));
    }
}

/// <summary>A start whose first frame comes during a question.</summary>
public class StartAsksWhoStreamsFirstFrameTests : StartAsksWhoStreamsTestBase
{
    /// <summary>
    /// A slow computer or link can deliver the first frame while the device is asked why none came. The
    /// frames then hide the answers, but they are the proof that the stream runs.
    /// </summary>
    [Theory]
    [InlineData("SYSTem:ERRor?")]
    [InlineData("SYSTem:StreamData?")]
    public async Task StartStreamingAsync_WhenTheFirstFrameComesDuringAQuestion_IsConfirmed(string question)
    {
        var board = new SdBoardDouble { Firmware = "3.10.0" };
        using var device = await ConnectWithAnalog0Async(board);
        using var ended = new CancellationTokenSource();
        // One for the question ahead of the start.
        board.StreamingStateAnswers = 1;
        var frames = Task.Run(async () =>
        {
            while (!board.Commands
                .SkipWhile(command => !command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal))
                .Contains(question))
            {
                ended.Token.ThrowIfCancellationRequested();
                await Task.Delay(5);
            }

            while (!ended.IsCancellationRequested)
            {
                board.SendSamples(value: 88, count: 1);
                await Task.Delay(10);
            }
        });

        try
        {
            // Longer than the usual bound: two questions wait out their limit first.
            await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound * 3);

            Assert.True(device.IsStreaming);
        }
        finally
        {
            await ended.CancelAsync();
        }

        await frames.WaitAsync(SdBoardDouble.Bound);
    }
}

/// <summary>A start and the stop after it, with and without another client.</summary>
public class StopAfterAStartThatAskedTests : StartAsksWhoStreamsTestBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartStreamingAsync_OnAnIdleBoard_AsksOnce(bool usb)
    {
        var board = new SdBoardDouble { IsUsbConnection = usb, Firmware = "3.10.0" };
        using var device = await ConnectWithAnalog0Async(board);
        var sent = board.Commands.Count;
        var answersStart = Task.Run(async () =>
        {
            await board.Received("SYSTem:StartStreamData");
            board.SendSamples(value: 88, count: 5);
        });

        await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);
        await answersStart;

        var questions = board.Commands.Skip(sent)
            .TakeWhile(command => !command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal))
            .Where(command => command is "*IDN?" or "SYSTem:StreamData?" or "SYSTem:STReam:INTerface?");
        Assert.Equal(["*IDN?", "SYSTem:StreamData?", "*IDN?"], questions);
        Assert.DoesNotContain("SYSTem:StopStreamData", board.Commands.Skip(sent));
    }

    /// <summary>The quiet window behind a bare number made each start 0.25 s longer.</summary>
    [Fact]
    public async Task GetStreamOwnerAsync_WhenTheBoardHasAnswered_WaitsForNothingMore()
    {
        var board = new SdBoardDouble { Firmware = "3.10.0" };
        using var device = await ConnectWithAnalog0Async(board);
        var clock = new FakeTimeProvider();
        device.SetTimeProviderForTesting(clock);
        var sent = board.Commands.Count;

        var owner = device.GetStreamOwnerAsync();
        await FakeClockPump.UntilAsync(clock, AskedAsync(), TimeSpan.FromMilliseconds(5), "The question never went out.");

        // From here on the clock stands still, so any wait would last for good.
        Assert.Equal(DeviceStreamOwner.None, await owner.WaitAsync(SdBoardDouble.Bound));

        async Task AskedAsync()
        {
            while (!board.Commands.Skip(sent).Contains("SYSTem:StreamData?"))
            {
                await Task.Delay(1);
            }
        }
    }

    /// <summary>On a busy computer the replies are in before the exchange knows that its questions are out.</summary>
    [Fact]
    public async Task GetStreamOwnerAsync_WhenTheRepliesComeBeforeTheSendReturns_AsksTheShortWay()
    {
        var board = new SdBoardDouble { Firmware = "3.10.0" };
        using var device = await ConnectWithAnalog0Async(board);
        board.IsStreaming = true;
        device.BeforeSendReturns = () => Thread.Sleep(50);
        var sent = board.Commands.Count;

        for (var i = 0; i < 2; i++)
        {
            Assert.NotEqual(DeviceStreamOwner.None, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        }

        string[] questions = ["*IDN?", "SYSTem:StreamData?", "*IDN?", "SYSTem:STReam:INTerface?", "*IDN?"];
        Assert.Equal([.. questions, .. questions], board.Commands.Skip(sent));
    }

    /// <summary>The reply that ends the question can be late. It must not pass for the one of the next question.</summary>
    [Fact]
    public async Task GetStreamOwnerAsync_WhenTheReplyBehindTheAnswerIsLate_WaitsForItNextTime()
    {
        var board = new SdBoardDouble { Firmware = "3.10.0" };
        using var device = await ConnectWithAnalog0Async(board);
        board.DelayAnswers("*IDN?", 0, 1000);
        Assert.Equal(DeviceStreamOwner.None, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));

        board.IsStreaming = true;
        var sent = board.Commands.Count;

        Assert.NotEqual(DeviceStreamOwner.None, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        Assert.Equal(["*IDN?", "*IDN?", "SYSTem:StreamData?"], board.Commands.Skip(sent).Take(3));
    }

    [Fact]
    public async Task StartStreamingAsync_AfterTheCallerStoppedTheStreamOfTheOtherClient_Starts()
    {
        var board = new SdBoardDouble { IsUsbConnection = false, Firmware = "3.10.0" };
        using var device = await ConnectWithAnalog0Async(board);
        StreamForAnotherClient(board, StreamInterface.Usb);

        await device.StopStreamingAsync().WaitAsync(SdBoardDouble.Bound);
        await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.True(board.IsStreaming);
        Assert.Equal(0b01u, board.AnalogMask);
        Assert.Equal(0, board.TakenOverStreams);
    }

    /// <summary>
    /// A synchronous start cannot ask, and a refused one looks like a running stream. The usual cleanup
    /// of a caller must not end the log then.
    /// </summary>
    [Theory]
    [InlineData(true, StreamInterface.SdCard, "3.5.0")]
    [InlineData(true, StreamInterface.SdCard, "3.10.0")]
    [InlineData(false, StreamInterface.SdCard, "3.10.0")]
    [InlineData(true, StreamInterface.Wifi, "3.10.0")]
    public async Task StopStreaming_AfterAStartWhileAnotherClientHasTheBoard_LeavesItRunning(
        bool usb, StreamInterface streamsTo, string firmware)
    {
        var board = new SdBoardDouble { IsUsbConnection = usb, Firmware = firmware };
        using var device = await ConnectWithAnalog0Async(board);
        StreamForAnotherClient(board, streamsTo);
        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");
        Assert.True(device.IsStreaming);

        device.StopStreaming();
        device.Disconnect();

        Assert.DoesNotContain("SYSTem:StopStreamData", board.Commands);
        Assert.True(board.IsStreaming);
        Assert.Equal(streamsTo == StreamInterface.SdCard, board.SdEnabled);
        Assert.False(device.IsStreaming);
    }

    /// <summary>
    /// Firmware before 3.5.0 does not say whether a stream to USB is recorded too. A start leaves it alone,
    /// and does not say that another client has the board. To initialize the connection stops it.
    /// </summary>
    [Fact]
    public async Task StartStreamingAsync_WhenTheFirmwareCannotSayWhereAStreamGoes_IsRefusedUntilTheConnect()
    {
        var board = new SdBoardDouble { Identification = OldIdentification };
        StreamForAnotherClient(board, StreamInterface.Usb);
        await using var device = board.ConnectDevice();

        await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound));
        Assert.All(board.Commands, command => Assert.EndsWith("?", command));
        Assert.True(board.IsStreaming);

        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);
        device.EnableChannel(device.Channels.First(channel => channel.Type == ChannelType.Analog));
        await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);
        Assert.True(board.IsStreaming);
        Assert.Equal(0, board.TakenOverStreams);
    }

    /// <summary>The same stream on a connection that is initialized comes to this link, so it is stopped first.</summary>
    [Fact]
    public async Task StartStreamingAsync_AfterAStreamWasLeftOnOldFirmware_StopsItFirst()
    {
        var board = new SdBoardDouble { Identification = OldIdentification };
        using var device = await ConnectWithAnalog0Async(board);
        StreamForAnotherClient(board, StreamInterface.Usb);

        await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.Equal(0, board.TakenOverStreams);
        Assert.Equal(0b01u, board.AnalogMask);
        Assert.True(board.IsStreaming);
    }
}

/// <summary>A stop around the first frame, and the way out of a stream without an owner.</summary>
public class StopBeforeTheFirstFrameTests : StartAsksWhoStreamsTestBase
{
    /// <summary>
    /// Only a clear answer that the board works for another client, or records, holds the stop back.
    /// With each other answer the stream can be the one of this object, and that is always stopped.
    /// </summary>
    [Theory]
    [InlineData(DeviceStreamOwner.OtherClient, false)]
    [InlineData(DeviceStreamOwner.SdCard, false)]
    [InlineData(DeviceStreamOwner.None, true)]
    [InlineData(DeviceStreamOwner.ThisConnection, true)]
    [InlineData(DeviceStreamOwner.Unknown, true)]
    [InlineData(DeviceStreamOwner.NotSupported, true)]
    public async Task StopStreaming_BeforeTheFirstFrame_SendsTheStopUnlessTheBoardWorksForAnother(
        DeviceStreamOwner owner, bool sendsStop)
    {
        // Only a connection that is not initialized gives NotSupported, here for firmware 3.1.
        var isOld = owner == DeviceStreamOwner.NotSupported;
        var board = isOld
            ? new SdBoardDouble { IsUsbConnection = false, Identification = OldIdentification, AnswersStreamInterface = false }
            : new SdBoardDouble { IsUsbConnection = false, Firmware = "3.10.0" };
        await using var device = isOld ? board.ConnectDevice() : await ConnectWithAnalog0Async(board);
        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");
        board.IsStreaming = owner != DeviceStreamOwner.None;
        board.Interface = owner switch
        {
            DeviceStreamOwner.OtherClient => StreamInterface.Usb,
            DeviceStreamOwner.SdCard => StreamInterface.SdCard,
            _ => StreamInterface.Wifi
        };
        board.StreamingStateAnswers = owner == DeviceStreamOwner.Unknown ? 0 : int.MaxValue;
        Assert.Equal(owner, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        var sent = board.Commands.Count;

        device.StopStreaming();
        device.Disconnect();

        Assert.Equal(sendsStop, board.Commands.Skip(sent).Contains("SYSTem:StopStreamData"));
        Assert.Equal(!sendsStop, board.IsStreaming);
        Assert.False(device.IsStreaming);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopStreaming_BeforeTheFirstFrameOfAnOwnStream_StopsIt(bool boardAnswers)
    {
        // A slow rate, or a board that says nothing.
        var board = new SdBoardDouble();
        using var device = await ConnectWithAnalog0Async(board);
        device.SampleRateHz = 1;
        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");
        board.StreamingStateAnswers = boardAnswers ? int.MaxValue : 0;

        device.StopStreaming();
        device.Disconnect();

        Assert.False(board.IsStreaming);
        Assert.False(device.IsStreaming);
    }

    [Fact]
    public async Task StopStreaming_AfterTheFirstFrame_StopsWithoutAQuestion()
    {
        var board = new SdBoardDouble();
        using var device = await ConnectWithAnalog0Async(board);
        var samples = 0;
        device.Channels.First(channel => channel.Type == ChannelType.Analog).SampleReceived +=
            (_, _) => Interlocked.Increment(ref samples);
        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");
        var sent = board.Commands.Count;
        for (var i = 0; i < 5; i++)
        {
            board.SendSamples(value: 88, count: 1);
            await Task.Delay(20);
        }

        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref samples) == 5, SdBoardDouble.Bound));

        device.StopStreaming();
        await board.Received("SYSTem:StopStreamData");

        Assert.Equal(["SYSTem:StopStreamData"], board.Commands.Skip(sent));
        Assert.False(board.IsStreaming);
    }

    [Fact]
    public async Task StopStreaming_InsideAnOperationOfTheCaller_AsksToo()
    {
        var board = new SdBoardDouble { Firmware = "3.10.0" };
        using var device = await ConnectWithAnalog0Async(board);
        StreamForAnotherClient(board, StreamInterface.SdCard);

        await device.RunExclusiveAsync(_ =>
        {
            device.StartStreaming();
            device.StopStreaming();
            return Task.CompletedTask;
        }).WaitAsync(SdBoardDouble.Bound);

        Assert.DoesNotContain("SYSTem:StopStreamData", board.Commands);
        Assert.True(board.IsStreaming);
    }

    /// <summary>
    /// The board goes on when the program that started the stream closes. Nobody can stop it there then,
    /// so the message names the way out, and the way out must work.
    /// </summary>
    [Theory]
    [InlineData(true, StreamInterface.Wifi, false)]
    [InlineData(true, StreamInterface.Wifi, true)]
    [InlineData(true, StreamInterface.SdCard, false)]
    [InlineData(false, StreamInterface.Usb, false)]
    [InlineData(false, StreamInterface.Usb, true)]
    [InlineData(false, StreamInterface.SdCard, false)]
    public async Task StartStreamingAsync_AfterAStreamWithoutAnOwner_WorksOnceTheUserHasConnectedAgain(
        bool usb, StreamInterface streamsTo, bool sameObject)
    {
        var board = new SdBoardDouble { IsUsbConnection = usb, Firmware = "3.10.0" };
        using var first = await ConnectWithAnalog0Async(board);
        StreamForAnotherClient(board, streamsTo);
        var refused = await Assert.ThrowsAsync<DeviceInUseByOtherClientException>(
            () => first.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound));
        Assert.Contains("disconnect and connect again", refused.Message, StringComparison.Ordinal);

        first.Disconnect();
        Assert.True(board.IsStreaming);
        SdBoardDevice? other = null;
        if (sameObject)
        {
            first.Connect();
            await first.InitializeAsync().WaitAsync(SdBoardDouble.Bound);
        }
        else
        {
            other = await board.ConnectInitializedDeviceAsync();
        }

        using (other)
        {
            var device = other ?? first;
            Assert.False(board.IsStreaming);
            device.EnableChannel(device.Channels.First(channel => channel.Type == ChannelType.Analog));
            await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);

            Assert.True(board.IsStreaming);
            Assert.Equal(0b01u, board.AnalogMask);
            Assert.Equal(0, board.TakenOverStreams);
        }
    }
}

/// <summary>What the tests of a start that asks first have in common.</summary>
public abstract class StartAsksWhoStreamsTestBase
{
    private protected const string OldIdentification = "DAQiFi,Nq1,0,01-02";

    private protected static async Task<SdBoardDevice> ConnectWithAnalog0Async(SdBoardDouble board)
    {
        var device = await board.ConnectInitializedDeviceAsync();
        device.EnableChannel(device.Channels.First(channel => channel.Type == ChannelType.Analog));
        await board.Received("ENAble:VOLTage:DC 1");
        return device;
    }

    private protected static void StreamForAnotherClient(SdBoardDouble board, StreamInterface to)
    {
        board.AnalogMask = 0b10;
        board.Interface = to;
        board.SdEnabled = to is StreamInterface.SdCard or StreamInterface.All;
        board.StreamRateHz = OtherClientsRateHz;
        board.IsStreaming = true;
    }

    private protected const int OtherClientsRateHz = 1000;
}
