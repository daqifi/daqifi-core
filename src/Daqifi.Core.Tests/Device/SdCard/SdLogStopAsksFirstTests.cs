using Daqifi.Core.Communication;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Tests.TestSupport;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// The board has one stream, and it obeys a stop from any connection. So the stop of an own log asks
/// first. Only the answer that another client has the board holds it back; without a clear answer the
/// stop goes out.
/// </summary>
public class SdLogStopAsksFirstTests : SdLogStopTestBase
{
    [Theory]
    [InlineData("StopSdCardLoggingAsync", true)]
    [InlineData("StopSdCardLoggingAsync", false)]
    [InlineData("StopStreaming", true)]
    [InlineData("StopStreaming", false)]
    public async Task StopOfAnOwnLog_AfterAnotherClientTookTheBoard_SendsNothingAndFreesTheCard(string stop, bool overUsb)
    {
        var board = new SdBoardDouble { Firmware = "3.10.1" };
        using var device = await LogAsync(board, overUsb);
        StreamForAnotherClient(board);
        var sent = board.Commands.Count;

        await StopAsync(device, stop);
        // A second stop has no log to end, so it must not end the stream of the other client either.
        await StopAsync(device, stop);
        Assert.False(device.IsLoggingToSdCard);
        Assert.False(device.IsStreaming);
        await AnswerToAQuestionAsync(device);

        Assert.All(board.Commands.Skip(sent), command => Assert.EndsWith("?", command));
        Assert.True(board.IsStreaming);
        Assert.Equal(2, board.Format);
        // One question for the first stop, none for the second, and the one of this test.
        Assert.Equal([.. Questions, .. Questions], board.Commands.Skip(sent));

        // The card is not locked: the next log starts once the other client has ended its stream.
        board.IsStreaming = false;
        board.IsUsbConnection = true;
        await device.StartSdCardLoggingAsync("next.bin").WaitAsync(SdBoardDouble.Bound);
        sent = board.Commands.Count;
        await StopAsync(device, stop);
        await board.Received("SYSTem:COMMunicate:LAN:ENAbled 1");
        Assert.Contains(StopStream, board.Commands.Skip(sent));
    }

    /// <summary>A number shows that all earlier replies are in or lost, so lost ones must not add up.</summary>
    [Theory]
    [InlineData("StopSdCardLoggingAsync")]
    [InlineData("StopStreaming")]
    public async Task StopOfAnOwnLog_AfterManyLostRepliesBehindANumber_StillAsksFirst(string stop)
    {
        var board = new SdBoardDouble { Firmware = "3.10.1" };
        using var device = await LogAsync(board, overUsb: true);
        board.LosesIdentificationBehindStreamData = true;
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(
                DeviceStreamOwner.ThisConnection, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        }

        board.LosesIdentificationBehindStreamData = false;
        StreamForAnotherClient(board);
        var sent = board.Commands.Count;

        await StopAsync(device, stop);
        await AnswerToAQuestionAsync(device);

        Assert.All(board.Commands.Skip(sent), command => Assert.EndsWith("?", command));
        Assert.True(board.IsStreaming);
    }

    /// <summary>The late reply to the first question comes ahead of the slow answer to the second.</summary>
    [Theory]
    [InlineData("StopSdCardLoggingAsync", true)]
    [InlineData("StopSdCardLoggingAsync", false)]
    [InlineData("StopStreaming", true)]
    [InlineData("StopStreaming", false)]
    public async Task StopOfAnOwnLog_WhenALateReplyComesAheadOfTheAnswer_StillWaitsForTheAnswer(string stop, bool overUsb)
    {
        var board = new SdBoardDouble { Firmware = "3.10.1" };
        using var device = await LogAsync(board, overUsb);
        StreamForAnotherClient(board);
        board.DelayAnswers("*IDN?", 0, 400);
        board.DelayAnswers("SYSTem:STReam:INTerface?", 750);
        var sent = board.Commands.Count;

        await StopAsync(device, stop);
        await AnswerToAQuestionAsync(device);

        Assert.All(board.Commands.Skip(sent), command => Assert.EndsWith("?", command));
        Assert.True(board.IsStreaming);
        Assert.False(device.IsLoggingToSdCard);
    }

    /// <summary>
    /// On a busy computer each reply is in before the exchange knows that its question is out. That is an answer
    /// as any other: to wait on for more would use up the time that a stop has, and then the stop goes out.
    /// </summary>
    [Theory]
    [InlineData("StopSdCardLoggingAsync")]
    [InlineData("StopStreaming")]
    public async Task StopOfAnOwnLog_WhenTheRepliesComeBeforeTheSendReturns_TakesThemAtOnce(string stop)
    {
        var board = new SdBoardDouble { Firmware = "3.10.1" };
        using var device = await LogAsync(board, overUsb: true);
        StreamForAnotherClient(board);
        var sent = board.Commands.Count;
        device.BeforeSendReturns = () => Thread.Sleep(50);

        // With SaysWhoStreams, an exchange that waits on does so for longer than this.
        await Task.Run(() => StopAsync(device, stop)).WaitAsync(SdBoardDouble.Bound / 2);

        Assert.Equal(Questions, board.Commands.Skip(sent));
        Assert.True(board.IsStreaming);
    }

    /// <summary>
    /// Every question asks for all replies that are missing and one more, and past a limit Core asks nothing
    /// for a while. So one round may add one lost reply at most.
    /// </summary>
    [Fact]
    public async Task GetStreamOwnerAsync_WhenTheRepliesBehindTheNumbersAreLost_AsksForOneMoreNextTime()
    {
        var board = new SdBoardDouble { Firmware = "3.10.1", AnswersStreamInterface = false };
        using var device = await LogAsync(board, overUsb: true);
        board.LosesIdentificationBehindStreamData = true;
        var sent = board.Commands.Count;

        await AnswerToAQuestionAsync(device);
        Assert.Equal(["*IDN?", "SYSTem:StreamData?", "*IDN?", "SYSTem:STReam:INTerface?"], board.Commands.Skip(sent));
        sent = board.Commands.Count;

        await AnswerToAQuestionAsync(device);
        Assert.Equal(["*IDN?", "*IDN?", "SYSTem:StreamData?"], board.Commands.Skip(sent).Take(3));
    }

    /// <summary>A log on the card is "not this connection" for others, but not for the object that started one.</summary>
    [Theory]
    [InlineData("StopSdCardLoggingAsync")]
    [InlineData("StopStreaming")]
    public async Task StopOfAnOwnLog_ThatTheBoardStillWrites_IsForThisConnection_AndGoesOut(string stop)
    {
        var board = new SdBoardDouble { Firmware = "3.10.1" };
        using var device = await LogAsync(board, overUsb: true);
        Assert.Equal(
            DeviceStreamOwner.ThisConnection, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));
        var sent = board.Commands.Count;

        await StopAsync(device, stop);
        await board.Received("SYSTem:COMMunicate:LAN:ENAbled 1");

        Assert.Equal(StopSequence(overUsb: true), board.Commands.Skip(sent).Where(command => !command.EndsWith('?')));
        Assert.False(board.IsStreaming);
        Assert.False(device.IsLoggingToSdCard);
    }

    /// <summary>
    /// Another client has ended the log and records to USB and the card at once. Core never logs that way,
    /// so here the board says whose log it is.
    /// </summary>
    [Theory]
    [InlineData("StopSdCardLoggingAsync", true)]
    [InlineData("StopSdCardLoggingAsync", false)]
    [InlineData("StopStreaming", true)]
    [InlineData("StopStreaming", false)]
    public async Task StopOfAnOwnLog_AfterAnotherClientStartedALogThatTheBoardCanTellApart_LeavesThatLogAlone(
        string stop, bool overUsb)
    {
        var board = new SdBoardDouble { Firmware = "3.10.1" };
        using var device = await LogAsync(board, overUsb);
        board.Interface = StreamInterface.All;
        board.Format = 2;
        board.SaysWhoStreams = true;
        var sent = board.Commands.Count;

        await StopAsync(device, stop);
        await StopAsync(device, stop);
        Assert.Equal(DeviceStreamOwner.SdCard, await device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound));

        Assert.All(board.Commands.Skip(sent), command => Assert.EndsWith("?", command));
        Assert.True(board.IsStreaming);
        Assert.True(board.SdEnabled);
        Assert.False(device.IsLoggingToSdCard);
    }
}

/// <summary>The stop of an own log when no answer names another client. One class per link, so that they run at the same time.</summary>
public abstract class SdLogStopWithoutAnotherClientTests(bool overUsb) : SdLogStopTestBase
{
    public class OverUsb() : SdLogStopWithoutAnotherClientTests(overUsb: true);

    public class OverWifi() : SdLogStopWithoutAnotherClientTests(overUsb: false);

    public static TheoryData<string, string> AnswersThatDoNotNameAnotherClient()
    {
        var data = new TheoryData<string, string>();
        foreach (var stop in new[] { "StopSdCardLoggingAsync", "StopStreaming" })
        {
            // The board does not say whose log it writes. So this is the answer for a log of
            // another client too, and the stop ends that one.
            data.Add(stop, "it records");
            data.Add(stop, "it streams to this link");
            data.Add(stop, "it does not stream");
            data.Add(stop, "none");
            data.Add(stop, "late");
            data.Add(stop, "not where the stream goes");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AnswersThatDoNotNameAnotherClient))]
    public async Task StopOfAnOwnLog_WhenTheAnswerDoesNotNameAnotherClient_SendsAllOfIt(string stop, string answer)
    {
        var board = new SdBoardDouble { Firmware = "3.10.1", AnswersStreamInterface = answer != "not where the stream goes" };
        using var device = await LogAsync(board, overUsb);
        switch (answer)
        {
            case "it streams to this link":
                board.Interface = overUsb ? StreamInterface.Usb : StreamInterface.Wifi;
                break;
            case "it does not stream":
                board.IsStreaming = false;
                break;
            case "none":
                board.AnswersIdentification = false;
                board.StreamingStateAnswers = 0;
                break;
            case "late":
                board.DelayAnswers("SYSTem:StreamData?", 3000);
                break;
        }

        var sent = board.Commands.Count;

        await StopAsync(device, stop);
        await board.Received(overUsb ? "SYSTem:COMMunicate:LAN:ENAbled 1" : "SYSTem:STORage:SD:ENAble 0");

        Assert.Equal(StopSequence(overUsb), board.Commands.Skip(sent).Where(command => !command.EndsWith('?')));
        // One before the questions, which is not asked again, and one behind each question for a number.
        var numbers = board.Commands.Skip(sent).Count(
            command => command is "SYSTem:StreamData?" or "SYSTem:STReam:INTerface?");
        Assert.Equal(1 + numbers, board.Commands.Skip(sent).Count(command => command == "*IDN?"));
        Assert.Equal(answer is "it streams to this link" or "it does not stream", device.LastSdCardLogEndedEarly);
        Assert.False(board.IsStreaming);
        Assert.False(device.IsLoggingToSdCard);
        Assert.False(device.IsStreaming);
    }
}

/// <summary>The stop of an own log that the board ended by itself.</summary>
public class SdLogStopAfterAnEarlyEndTests : SdLogStopTestBase
{
    /// <summary>
    /// Firmware 3.10.0, when the card is not back 3 seconds after a write error: SD logging goes off, and
    /// the stream goes on over USB. Its samples can hide the answer to the question of the stop.
    /// </summary>
    [Theory]
    [InlineData("StopSdCardLoggingAsync", false)]
    [InlineData("StopSdCardLoggingAsync", true)]
    [InlineData("StopStreaming", false)]
    [InlineData("StopStreaming", true)]
    [InlineData("StopStreamingAsync", true)]
    public async Task StopOfAnOwnLog_ThatTheBoardEndedWhenItLostItsCard_StopsTheBoardAndSaysSo(
        string stop, bool onlySamplesTellIt)
    {
        var board = new SdBoardDouble { Firmware = "3.10.1" };
        using var device = await LogAsync(board, overUsb: true);
        Assert.False(device.LastSdCardLogEndedEarly);
        board.SdEnabled = false;
        board.Interface = StreamInterface.Usb;
        if (onlySamplesTellIt)
        {
            var samples = 0;
            device.StreamFrameDecoded += (_, _) => Interlocked.Increment(ref samples);
            board.SendSamples(value: 10, count: 5);
            await WaitUntil.ThatAsync(() => Volatile.Read(ref samples) > 0, "the samples to arrive");
            board.StreamingStateAnswers = 0;
        }

        if (stop == "StopStreamingAsync")
        {
            await Record.ExceptionAsync(() => device.StopStreamingAsync().WaitAsync(SdBoardDouble.Bound));
        }
        else
        {
            await StopAsync(device, stop);
        }

        await board.Received("SYSTem:COMMunicate:LAN:ENAbled 1");
        Assert.False(board.IsStreaming);
        Assert.False(device.IsLoggingToSdCard);
        Assert.True(device.LastSdCardLogEndedEarly);

        // A second stop does not take the answer back, and a new log does.
        board.StreamingStateAnswers = int.MaxValue;
        await StopAsync(device, "StopSdCardLoggingAsync");
        Assert.True(device.LastSdCardLogEndedEarly);
        await device.StartSdCardLoggingAsync("next.bin").WaitAsync(SdBoardDouble.Bound);
        Assert.False(device.LastSdCardLogEndedEarly);
        await StopAsync(device, "StopSdCardLoggingAsync");
        Assert.False(device.LastSdCardLogEndedEarly);
    }
}

/// <summary>The stop of an own log while something else goes on, and stops that do not ask.</summary>
public class SdLogStopDuringOtherWorkTests : SdLogStopTestBase
{
    /// <summary>A question would wait for the other operation, and the stop has to be in the queue at once.</summary>
    [Theory]
    [InlineData("StopSdCardLoggingAsync")]
    [InlineData("StopStreaming")]
    public async Task StopOfAnOwnLog_WhileAnotherOperationHasTheDevice_IsSentBehindItWithoutAQuestion(string stop)
    {
        var board = new SdBoardDouble { Firmware = "3.10.1" };
        using var device = await LogAsync(board, overUsb: true);
        var sent = board.Commands.Count;
        var started = new TaskCompletionSource();
        var ended = new TaskCompletionSource();
        var operation = device.RunExclusiveAsync(async _ =>
        {
            started.SetResult();
            await ended.Task;
        });
        await started.Task;

        await StopAsync(device, stop);
        Assert.Equal(sent, board.Commands.Count);
        ended.SetResult();
        await operation;
        await board.Received("SYSTem:COMMunicate:LAN:ENAbled 1");

        Assert.Equal(StopSequence(overUsb: true), board.Commands.Skip(sent));
    }

    /// <summary>As the MCP server stops a log.</summary>
    [Theory]
    [InlineData("StopSdCardLoggingAsync")]
    [InlineData("StopStreaming")]
    public async Task StopOfAnOwnLog_InsideAnOperationOfTheCaller_AsksToo(string stop)
    {
        var board = new SdBoardDouble { Firmware = "3.10.1" };
        using var device = await LogAsync(board, overUsb: true);
        StreamForAnotherClient(board);

        await device.RunExclusiveAsync(_ => StopAsync(device, stop)).WaitAsync(SdBoardDouble.Bound);

        await AnswerToAQuestionAsync(device);
        Assert.True(board.IsStreaming);
        Assert.False(device.IsLoggingToSdCard);
    }

    [Fact]
    public async Task StopOfAnOwnLog_DuringTheQuestionOfAnotherStop_IsRefused_AndTheFirstEndsTheLog()
    {
        var board = new SdBoardDouble { Firmware = "3.10.1" };
        using var device = await LogAsync(board, overUsb: true);
        board.HoldAnswer("SYSTem:StreamData?");

        var first = device.StopSdCardLoggingAsync();
        await board.Received("SYSTem:StreamData?", times: 2);
        await Assert.ThrowsAsync<SdCardBusyException>(() => device.StopSdCardLoggingAsync());
        Assert.Throws<SdCardBusyException>(device.StopStreaming);
        await Assert.ThrowsAsync<SdCardBusyException>(() => device.GetSdCardFilesAsync());
        board.ReleaseAnswer();
        await first.WaitAsync(SdBoardDouble.Bound);
        await board.Received("SYSTem:COMMunicate:LAN:ENAbled 1");

        Assert.False(board.IsStreaming);
        Assert.False(device.IsLoggingToSdCard);
    }

    [Fact]
    public async Task StopSdCardLoggingAsync_CancelledDuringTheQuestion_SendsNothingAndTheLogGoesOn()
    {
        var board = new SdBoardDouble { Firmware = "3.10.1" };
        using var device = await LogAsync(board, overUsb: true);
        board.HoldAnswer("SYSTem:StreamData?");
        using var cancelled = new CancellationTokenSource();

        var stop = device.StopSdCardLoggingAsync(cancelled.Token);
        await board.Received("SYSTem:StreamData?", times: 2);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop.WaitAsync(SdBoardDouble.Bound));

        board.ReleaseAnswer();
        Assert.True(device.IsLoggingToSdCard);
        Assert.True(board.IsStreaming);

        await device.StopSdCardLoggingAsync().WaitAsync(SdBoardDouble.Bound);
        await board.Received("SYSTem:COMMunicate:LAN:ENAbled 1");
        Assert.False(board.IsStreaming);
    }

    /// <summary>The start has asked already, and its own commands are what the cleanup takes back.</summary>
    [Fact]
    public async Task CleanupAfterALogStartThatFailed_StopsWithoutAQuestion()
    {
        var board = new SdBoardDouble { Firmware = "3.10.1", FindsCard = false };
        using var device = await board.ConnectInitializedDeviceAsync();

        await Assert.ThrowsAnyAsync<Exception>(
            () => device.StartSdCardLoggingAsync("new.bin").WaitAsync(SdBoardDouble.Bound));
        await board.Received("SYSTem:COMMunicate:LAN:ENAbled 1");

        Assert.Equal(1, board.Commands.Count(command => command == "SYSTem:StreamData?"));
        Assert.Contains(StopStream, board.Commands);
        Assert.False(board.IsStreaming);
    }

    /// <summary>The call for a caller that wants the board, whoever has it.</summary>
    [Fact]
    public async Task StopStreamingAsync_DuringAnOwnLog_StopsTheStreamOfAnotherClientToo()
    {
        var board = new SdBoardDouble { Firmware = "3.10.1" };
        using var device = await LogAsync(board, overUsb: true);
        StreamForAnotherClient(board);

        await device.StopStreamingAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.False(board.IsStreaming);
        Assert.False(device.IsLoggingToSdCard);
    }

    [Fact]
    public async Task Disconnect_DuringAnOwnLog_AsksNothing()
    {
        var board = new SdBoardDouble { Firmware = "3.10.1" };
        using var device = await LogAsync(board, overUsb: true);
        var sent = board.Commands.Count;

        device.Disconnect();

        Assert.Equal(sent, board.Commands.Count);
    }
}

/// <summary>What the tests of the stop of an own log have in common.</summary>
public abstract class SdLogStopTestBase
{
    private protected const string StopStream = "SYSTem:StopStreamData";

    private protected static readonly string[] Questions = ["*IDN?", "SYSTem:StreamData?", "*IDN?", "SYSTem:STReam:INTerface?", "*IDN?"];

    /// <summary>What ends a log over USB, and over WiFi, where the LAN is the link itself.</summary>
    private protected static string[] StopSequence(bool overUsb) =>
    [
        StopStream,
        "SYSTem:STReam:FORmat 0",
        "SYSTem:STORage:SD:ENAble 0",
        .. overUsb ? (string[])["SYSTem:STReam:INTerface 0", "SYSTem:COMMunicate:LAN:ENAbled 1"] : [],
    ];

    /// <summary>Has the device write a log of its own.</summary>
    private protected static async Task<SdBoardDevice> LogAsync(SdBoardDouble board, bool overUsb)
    {
        var device = await board.ConnectInitializedDeviceAsync();
        await device.StartSdCardLoggingAsync("own.bin").WaitAsync(SdBoardDouble.Bound);
        Assert.True(board.IsStreaming);
        Assert.Equal(StreamInterface.SdCard, board.Interface);
        board.IsUsbConnection = overUsb;
        return device;
    }

    /// <summary>Another client has stopped the log and streams CSV to itself, over the other link.</summary>
    private protected static void StreamForAnotherClient(SdBoardDouble board)
    {
        board.SdEnabled = false;
        board.Interface = board.IsUsbConnection ? StreamInterface.Wifi : StreamInterface.Usb;
        board.Format = 2;
        board.IsStreaming = true;
        board.SaysWhoStreams = true;
    }

    private protected static async Task StopAsync(SdBoardDevice device, string stop)
    {
        if (stop == "StopStreaming")
        {
            device.StopStreaming();
        }
        else
        {
            await device.StopSdCardLoggingAsync().WaitAsync(SdBoardDouble.Bound);
        }
    }

    /// <summary>The board answers in order, so a command sent before this has come in when it returns.</summary>
    private protected static Task AnswerToAQuestionAsync(SdBoardDevice device) =>
        device.GetStreamOwnerAsync().WaitAsync(SdBoardDouble.Bound);
}
