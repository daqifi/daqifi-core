using Daqifi.Core.Communication;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Internal;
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
public class SdOtherClientRecordingTests : SdOtherClientRecordingTestBase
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

    /// <summary>
    /// The object still says that it streams, but another program has started the one stream of the
    /// board again since, and gets the data now.
    /// </summary>
    [Theory]
    [InlineData("list")]
    [InlineData("storage")]
    [InlineData("download")]
    [InlineData("delete")]
    [InlineData("format")]
    [InlineData("log")]
    [InlineData("crc")]
    [InlineData("free space limit")]
    public async Task AnOperationOnTheCard_AfterAnotherClientTookTheStreamOver_IsRefusedAndTheirStreamGoesOn(string operation)
    {
        var board = new SdBoardDouble { Firmware = "3.10.1" };
        using var device = await board.ConnectInitializedDeviceAsync();
        await StreamToThisObjectAsync(board, device);
        board.Interface = StreamInterface.Wifi;
        var sent = board.Commands.Count;

        var error = await Record.ExceptionAsync(() => RunAsync(device, operation).WaitAsync(SdBoardDouble.Bound));

        Assert.True(board.IsStreaming);
        Assert.All(board.Commands.Skip(sent), command => Assert.EndsWith("?", command));
        Assert.IsType<SdCardInUseByOtherClientException>(error);
    }

    /// <summary>A frame of the stream before can be on its way still, and proves nothing.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOperationOnTheCard_WhenALateFrameComesInAfterTheTakeOver_IsRefused(bool overUsb)
    {
        var board = BoardOf(overUsb);
        using var device = await board.ConnectInitializedDeviceAsync();
        await StreamToThisObjectAsync(board, device);
        board.Interface = overUsb ? StreamInterface.Wifi : StreamInterface.Usb;
        var sent = board.Commands.Count;

        // Before the question, not during it: a frame that runs into the answer makes it unreadable,
        // and the operation is then refused for that.
        SendFrameThatComesIn(board, device);
        var error = await Record.ExceptionAsync(() => device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound));

        Assert.True(board.IsStreaming);
        Assert.All(board.Commands.Skip(sent), command => Assert.EndsWith("?", command));
        Assert.IsType<SdCardInUseByOtherClientException>(error);
    }

    /// <summary>A subscriber that blocks makes frames come out late, however long ago they were sent.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOperationOnTheCard_WhenABlockedCallbackLetsOldFramesOutAfterTheTakeOver_IsRefused(bool overUsb)
    {
        var board = BoardOf(overUsb);
        using var device = await board.ConnectInitializedDeviceAsync();
        await StreamToThisObjectAsync(board, device);
        using var blocked = new ManualResetEventSlim();
        using var released = new ManualResetEventSlim();
        device.StreamMessageReceived += (_, _) =>
        {
            blocked.Set();
            released.Wait(SdBoardDouble.Bound);
        };
        var deadline = Environment.TickCount64 + (long)SdBoardDouble.Bound.TotalMilliseconds;
        while (!blocked.IsSet && Environment.TickCount64 < deadline)
        {
            board.SendSamples(value: 10, count: 1);
            await Task.Delay(20);
        }

        Assert.True(blocked.IsSet);
        board.SendSamples(value: 10, count: 2);
        board.Interface = overUsb ? StreamInterface.Wifi : StreamInterface.Usb;
        var sent = board.Commands.Count;

        var operation = Record.ExceptionAsync(() => device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound));
        await Task.Delay(1050);
        released.Set();
        var error = await operation;

        Assert.True(board.IsStreaming);
        Assert.All(board.Commands.Skip(sent), command => Assert.EndsWith("?", command));
        Assert.IsType<SdCardInUseByOtherClientException>(error);
    }
}

/// <summary>An operation on the card while no other client has the board.</summary>
public class SdCardOperationWithoutOtherClientTests : SdOtherClientRecordingTestBase
{
    /// <summary>The board says that the stream comes to this connection, so it is paused and goes on after.</summary>
    [Fact]
    public async Task AnOperationOnTheCard_WhileTheBoardSaysThatItStreamsToThisObject_WorksAndTheStreamGoesOn()
    {
        var board = BoardOf(overUsb: true);
        using var device = await board.ConnectInitializedDeviceAsync();
        await StreamToThisObjectAsync(board, device);

        var files = await device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.Single(files);
        await board.Received("SYSTem:StartStreamData", times: 2);
        Assert.Contains("SYSTem:StopStreamData", board.Commands);
        Assert.True(device.IsStreaming);
    }

    /// <summary>Another program can start a stream after the answer, and a stop without a need would end it.</summary>
    [Theory]
    [InlineData("list", false)]
    [InlineData("list", true)]
    [InlineData("storage", false)]
    [InlineData("delete", false)]
    [InlineData("log", false)]
    [InlineData("log", true)]
    [InlineData("crc", true)]
    [InlineData("free space limit", true)]
    public async Task AnOperationOnTheCard_WhileTheBoardSaysThatItDoesNotStream_SendsNoStop(
        string operation, bool thisObjectSaysItStreams)
    {
        var board = BoardOf(overUsb: true);
        using var device = await board.ConnectInitializedDeviceAsync();
        if (thisObjectSaysItStreams)
        {
            await StreamToThisObjectAsync(board, device);
            board.IsStreaming = false;
        }

        // What the board double answers to some of them is not looked at here.
        await Record.ExceptionAsync(() => RunAsync(device, operation).WaitAsync(SdBoardDouble.Bound));

        Assert.Contains("SYSTem:StreamData?", board.Commands);
        Assert.DoesNotContain("SYSTem:StopStreamData", board.Commands);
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
}

/// <summary>An operation on the card while the board does not say who has it.</summary>
public class SdCardOperationWithoutAnAnswerTests : SdOtherClientRecordingTestBase
{
    /// <summary>
    /// The frames of a stream can hide each answer. They are no proof, also not while this object says
    /// that it streams. The way out is the stop of the caller.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOperationOnTheCard_WhileFramesHideTheAnswer_IsRefusedUntilTheCallerStopsTheStream(
        bool thisObjectSaysItStreams)
    {
        var board = BoardOf(overUsb: true);
        using var device = await board.ConnectInitializedDeviceAsync();
        if (thisObjectSaysItStreams)
        {
            await StreamToThisObjectAsync(board, device);
        }

        board.IsStreaming = true;
        board.StreamingStateAnswers = 0;
        var sent = board.Commands.Count;
        using var ended = new CancellationTokenSource();
        var frames = SendFramesAsync(board, ended.Token);

        try
        {
            var error = await Record.ExceptionAsync(() => device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound));

            Assert.True(board.IsStreaming);
            Assert.All(board.Commands.Skip(sent), command => Assert.EndsWith("?", command));
            Assert.Contains("stop the stream first", Assert.IsType<SdCardOperationException>(error).Message);

            board.StreamingStateAnswers = int.MaxValue;
            await device.StopStreamingAsync().WaitAsync(SdBoardDouble.Bound);
            Assert.Single(await device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound));
        }
        finally
        {
            await ended.CancelAsync();
            await frames.WaitAsync(SdBoardDouble.Bound);
        }
    }

    /// <summary>
    /// A board that gives no answer can stream for another program, so nothing is changed. The next
    /// try, with an answer, works.
    /// </summary>
    [Theory]
    [InlineData("list")]
    [InlineData("storage")]
    [InlineData("download")]
    [InlineData("delete")]
    [InlineData("format")]
    [InlineData("log")]
    public async Task AnOperationOnTheCard_WhileTheBoardDoesNotSayWhetherItStreams_ChangesNothingAndCanBeTriedAgain(
        string operation)
    {
        var board = new SdBoardDouble { Firmware = "3.10.1", StreamingStateAnswers = 0 };
        using var device = await board.ConnectInitializedDeviceAsync();
        board.IsStreaming = true;
        board.Interface = StreamInterface.Wifi;

        var error = await Record.ExceptionAsync(() => RunAsync(device, operation).WaitAsync(SdBoardDouble.Bound));

        Assert.True(board.IsStreaming);
        Assert.All(board.Commands, command => Assert.EndsWith("?", command));
        var message = Assert.IsType<SdCardOperationException>(error).Message;
        Assert.Contains("did not answer", message);
        Assert.Contains("Try again.", message);
        Assert.DoesNotContain("another program", message);

        board.StreamingStateAnswers = int.MaxValue;
        board.IsStreaming = false;
        Assert.Single(await device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound));
    }
}

/// <summary>The question who has the stream of the board.</summary>
public class StreamOwnerQuestionTests : SdOtherClientRecordingTestBase
{
    [Theory]
    [InlineData(false, StreamInterface.SdCard, true, DeviceStreamOwner.None)]
    [InlineData(true, StreamInterface.Usb, true, DeviceStreamOwner.ThisConnection)]
    [InlineData(true, StreamInterface.Wifi, true, DeviceStreamOwner.OtherClient)]
    [InlineData(true, StreamInterface.SdCard, true, DeviceStreamOwner.SdCard)]
    [InlineData(true, StreamInterface.All, true, DeviceStreamOwner.SdCard)]
    [InlineData(true, StreamInterface.Usb, false, DeviceStreamOwner.Unknown)]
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

    /// <summary>For example with no channel on: the board streams to this connection, but sends nothing.</summary>
    [Fact]
    public async Task GetStreamOwnerAsync_WhileTheStreamOfThisObjectIsQuiet_AsksTheBoard()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        await StreamToThisObjectAsync(board, device);

        Assert.Equal(
            DeviceStreamOwner.ThisConnection,
            await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
    }

    [Fact]
    public async Task GetStreamOwnerAsync_DuringTheLogOfThisObject_IsThisConnection()
    {
        var board = new SdBoardDouble { Firmware = "3.10.1" };
        using var device = await board.ConnectInitializedDeviceAsync();
        await device.StartSdCardLoggingAsync("new.bin").WaitAsync(SdBoardDouble.Bound);

        Assert.Equal(StreamInterface.SdCard, board.Interface);
        Assert.Equal(
            DeviceStreamOwner.ThisConnection,
            await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
    }
}

/// <summary>A late answer must not be read as the answer to another question.</summary>
public class SdCardOperationLateAnswerTests : SdOtherClientRecordingTestBase
{
    /// <summary>
    /// A board that streams answers a WiFi connection late. A late answer to one question must not
    /// be read as the answer to another: the 1 for "it streams" is also the number of WiFi.
    /// </summary>
    [Theory]
    [InlineData(1200, 550, 700)]
    [InlineData(1200, 800, 850)]
    public async Task AnOperationOnTheCard_WhenTheAnswersComeLate_IsRefusedAndTheStreamOverUsbGoesOn(
        int firstStateDelayMs, int secondStateDelayMs, int interfaceDelayMs)
    {
        var board = BoardOf(overUsb: false);
        using var device = await board.ConnectInitializedDeviceAsync();
        StreamToAnotherClientOverUsb(board);
        board.DelayAnswers("SYSTem:StreamData?", firstStateDelayMs, secondStateDelayMs);
        board.DelayAnswers("SYSTem:STReam:INTerface?", interfaceDelayMs);

        var error = await Record.ExceptionAsync(() => device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound));

        AssertOnlyAsked(board);
        Assert.IsType<SdCardOperationException>(error);
        Assert.Single(board.Commands, command => command == "SYSTem:StreamData?");

        // The late answers are still on their way, or have come in by now. The next try does not
        // take one of them for its own.
        error = await Record.ExceptionAsync(() => device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound));

        AssertOnlyAsked(board);
        Assert.NotNull(error);
    }

    /// <summary>What was true when a late answer was given can be wrong when it comes in.</summary>
    [Theory]
    [InlineData("SYSTem:StreamData?", 1500)]
    [InlineData("SYSTem:STReam:INTerface?", 1500)]
    [InlineData("*IDN?", 7500)] // The connect sends a stop, and the board has seven seconds after one.
    public async Task AnOperationOnTheCard_AfterALateAnswerToTheOneBefore_ReadsOnlyItsOwnAnswers(
        string lateAnswer, int delayMs)
    {
        var board = BoardOf(overUsb: false);
        using var device = await board.ConnectInitializedDeviceAsync();

        // A stream to this connection, at the time of the first question.
        board.IsStreaming = true;
        board.DelayAnswers(lateAnswer, delayMs);
        await Assert.ThrowsAsync<SdCardOperationException>(
            () => device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound));

        // The late answer can take longer than the next try waits. That one is refused too.
        StreamToAnotherClientOverUsb(board);
        Exception? error = null;
        for (var attempt = 0; attempt < 3 && error is not SdCardInUseByOtherClientException; attempt++)
        {
            error = await Record.ExceptionAsync(() => device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound));
            Assert.IsAssignableFrom<SdCardOperationException>(error);
            AssertOnlyAsked(board);
        }

        Assert.IsType<SdCardInUseByOtherClientException>(error);

        board.IsStreaming = false;
        Assert.Single(await device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound));
    }
}

/// <summary>The question who has the stream, when answers get lost.</summary>
public class StreamOwnerLostAnswerTests : SdOtherClientRecordingTestBase
{
    /// <summary>
    /// Nothing says whether an answer that did not come is late or lost. One more question than the
    /// board still owes answers to settles it, and a board that stays silent is not asked without end.
    /// </summary>
    [Fact]
    public async Task GetStreamOwnerAsync_AfterLostAnswers_WorksAgain_ButDoesNotAskASilentBoardWithoutEnd()
    {
        var board = BoardOf(overUsb: false);
        using var device = await board.ConnectInitializedDeviceAsync();
        board.IsStreaming = true;

        board.AnswersIdentification = false;
        Assert.Equal(DeviceStreamOwner.Unknown, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        Assert.Equal(["*IDN?"], board.Commands);
        board.AnswersIdentification = true;
        Assert.Equal(DeviceStreamOwner.ThisConnection, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));

        board.AnswersIdentification = false;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            Assert.Equal(DeviceStreamOwner.Unknown, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        }

        var sent = board.Commands.Count;
        board.AnswersIdentification = true;
        Assert.Equal(DeviceStreamOwner.Unknown, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        Assert.Equal(sent, board.Commands.Count);

        // Whatever is still owed by then is lost, so the connection is not locked for good.
        device.RepliesComeWithin = TimeSpan.Zero;
        Assert.Equal(DeviceStreamOwner.ThisConnection, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        sent = board.Commands.Count;
        Assert.Equal(DeviceStreamOwner.ThisConnection, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        Assert.Equal(["*IDN?", "SYSTem:StreamData?", "*IDN?", "SYSTem:STReam:INTerface?", "*IDN?"], board.Commands.Skip(sent));
    }
}

/// <summary>An operation on the card at the moment when a log ends or a stream begins.</summary>
public class SdCardOperationTimingTests : SdOtherClientRecordingTestBase
{
    /// <summary>
    /// The firmware answers nothing until it has closed a log, and gives itself 5 seconds for that.
    /// </summary>
    [Theory]
    [InlineData("list", 1500)]
    [InlineData("list", 5000)]
    [InlineData("log", 1500)]
    public async Task AnOperationOnTheCard_WhileTheBoardClosesTheLogOfThisObject_WaitsForIt(
        string operation, int closeTakesMs)
    {
        var board = BoardOf(overUsb: true);
        using var device = await board.ConnectInitializedDeviceAsync();
        await device.StartSdCardLoggingAsync("new.bin").WaitAsync(SdBoardDouble.Bound);
        await device.StopSdCardLoggingAsync().WaitAsync(SdBoardDouble.Bound);
        board.DelayAnswers("*IDN?", closeTakesMs);

        await RunAsync(device, operation).WaitAsync(SdBoardDouble.Bound);
    }

    /// <summary>Answers that stay away now and then over a long connection add up to nothing.</summary>
    [Fact]
    public async Task GetStreamOwnerAsync_AfterALostAnswerNowAndThen_StillAsks()
    {
        var board = BoardOf(overUsb: false);
        using var device = await board.ConnectInitializedDeviceAsync();
        board.IsStreaming = true;

        for (var i = 0; i < 5; i++)
        {
            board.AnswersIdentification = false;
            Assert.Equal(DeviceStreamOwner.Unknown, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
            board.AnswersIdentification = true;
            Assert.Equal(
                DeviceStreamOwner.ThisConnection, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        }
    }

    /// <summary>
    /// A start of this object that comes during the question waits for its end. The answer does not
    /// know of it, and the operation must not run in its stream.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOperationOnTheCard_WhenThisObjectStartsAStreamDuringTheQuestion_PausesIt(bool overUsb)
    {
        var board = BoardOf(overUsb);
        using var device = await board.ConnectInitializedDeviceAsync();
        board.HoldAnswer("SYSTem:StreamData?");

        var listing = device.GetSdCardFilesAsync();
        await board.Received("SYSTem:StreamData?");
        device.StartStreaming();
        board.ReleaseAnswer();
        Assert.Single(await listing.WaitAsync(SdBoardDouble.Bound));
        await board.Received("SYSTem:StartStreamData", times: 2);

        var commands = board.Commands
            .Select(command => command.Split(' ')[0])
            .Where(command => command is "SYSTem:StartStreamData" or "SYSTem:StopStreamData" or "SYSTem:STORage:SD:LIST?");
        Assert.Equal(
            ["SYSTem:StartStreamData", "SYSTem:StopStreamData", "SYSTem:STORage:SD:LIST?", "SYSTem:StartStreamData"],
            commands);
        Assert.True(board.IsStreaming);
        Assert.True(device.IsStreaming);
    }
}

/// <summary>
/// What the tests of a board that another client can use have in common. They wait for a board that
/// answers late or not at all, and xUnit runs the tests of one class one after the other. So they
/// are in several classes, which run at the same time.
/// </summary>
public abstract class SdOtherClientRecordingTestBase
{
    private protected static void StreamToAnotherClientOverUsb(SdBoardDouble board)
    {
        board.IsStreaming = true;
        board.Interface = StreamInterface.Usb;
    }

    private protected static void AssertOnlyAsked(SdBoardDouble board)
    {
        Assert.True(board.IsStreaming);
        Assert.All(board.Commands, command => Assert.EndsWith("?", command));
    }

    private protected static SdBoardDouble BoardOf(bool overUsb) => new()
    {
        IsUsbConnection = overUsb,
        Firmware = "3.10.1",
        Interface = overUsb ? StreamInterface.Usb : StreamInterface.Wifi,
    };

    /// <summary>Starts a stream, and waits until a frame of it has come in.</summary>
    private protected static async Task StreamToThisObjectAsync(SdBoardDouble board, SdBoardDevice device)
    {
        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");
        SendFrameThatComesIn(board, device);
        Assert.True(device.IsStreaming);
    }

    private protected static void SendFrameThatComesIn(SdBoardDouble board, SdBoardDevice device)
    {
        var framesBefore = ((IConsoleKeepAliveHost)device).InboundFrameCount;
        board.SendSamples(value: 10, count: 1);
        var cameIn = SpinWait.SpinUntil(
            () => ((IConsoleKeepAliveHost)device).InboundFrameCount > framesBefore, SdBoardDouble.Bound);
        Assert.True(cameIn, "The frame did not come in.");
    }

    /// <summary>Sends frames until the stream or the test ends.</summary>
    private protected static Task SendFramesAsync(SdBoardDouble board, CancellationToken ended) => Task.Run(
        async () =>
        {
            while (board.IsStreaming && !ended.IsCancellationRequested)
            {
                // The byte 10 in a frame is a line break to a text reader.
                board.SendSamples(value: 10, count: 1);
                await Task.Delay(20, CancellationToken.None);
            }
        },
        CancellationToken.None);

    private protected static Task RunAsync(SdBoardDevice device, string operation) => operation switch
    {
        "list" => device.GetSdCardFilesAsync(),
        "storage" => device.GetSdCardStorageAsync(),
        "download" => device.DownloadSdCardFileAsync("log.bin", new MemoryStream()),
        "delete" => device.DeleteSdCardFileAsync("log.bin"),
        "format" => device.FormatSdCardAsync(),
        "log" => device.StartSdCardLoggingAsync("new.bin"),
        "crc" => device.SetSdCardCrcProtectionAsync(true),
        "free space limit" => device.SetSdCardMinimumFreeSpaceAsync(1_000_000),
        _ => throw new ArgumentOutOfRangeException(nameof(operation)),
    };
}
