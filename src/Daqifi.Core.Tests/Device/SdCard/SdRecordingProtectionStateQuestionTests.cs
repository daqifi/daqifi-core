using Daqifi.Core.Device.Internal;
using Daqifi.Core.Device.SdCard;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static Daqifi.Core.Tests.Device.SdCard.SdDownloadTestSupport;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// The rules of <see cref="SdRecordingProtectionTests"/> while Core asks the board whether SD logging
/// is off.
/// </summary>
public class SdRecordingProtectionStateQuestionTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    public async Task StartStreaming_WhileTheBoardIsAsked_IsNotFollowedByAQuestion(int refusedStarts)
    {
        // Each refused start has Core ask the board, one after the other, and the start goes out
        // after the first of them. A question then would take the samples for its answer: on a real
        // board none arrived for 5 s.
        var board = new SdBoardDouble { AnswersSdState = false };
        using var device = await board.ConnectInitializedDeviceAsync();
        var host = (IStreamingSessionHost)device;
        var questions = Enumerable.Range(0, refusedStarts)
            .Select(_ => host.SwitchSdLoggingOffBeforeStartAsync(CancellationToken.None))
            .ToArray();
        await board.Received("SYSTem:STORage:SD:ENAble?");

        device.StartStreaming();
        Assert.DoesNotContain(board.Commands, IsStart);
        board.AnswersSdState = true;
        await Task.WhenAll(questions).WaitAsync(SdBoardDouble.Bound);

        await AssertNothingFollowsTheStartAsync(board);
        Assert.True(device.IsStreaming);
    }

    [Fact]
    public async Task StartStreaming_WhileNoQuestionIsAnswered_IsNotSentUntilOneIs()
    {
        // The first question ends with no answer, so the next one is asked in earnest. No stream
        // can run then, because a start needs the answer too.
        var board = new SdBoardDouble { AnswersSdState = false };
        using var device = await board.ConnectInitializedDeviceAsync();
        var host = (IStreamingSessionHost)device;

        await host.SwitchSdLoggingOffBeforeStartAsync(CancellationToken.None).WaitAsync(SdBoardDouble.Bound);
        Assert.Throws<SdCardBusyException>(device.StartStreaming);
        Assert.DoesNotContain(board.Commands, IsStart);

        board.AnswersSdState = true;
        var last = host.SwitchSdLoggingOffBeforeStartAsync(CancellationToken.None);
        device.StartStreaming();
        await last.WaitAsync(SdBoardDouble.Bound);
        await AssertNothingFollowsTheStartAsync(board);
    }

    [Fact]
    public async Task StartStreaming_RefusedSlowly_StillHasTheBoardAsked()
    {
        // The refused start is recorded as running until it has been taken back. The question that
        // follows from it must not take that for a stream.
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        device.Disconnect();
        device.Connect();
        device.OnRefusal = () => Thread.Sleep(500);

        Assert.Throws<SdCardBusyException>(device.StartStreaming);
        device.OnRefusal = null;

        await board.Received("SYSTem:STORage:SD:ENAble?");
        Assert.True(SpinWait.SpinUntil(() => TryStart(device), SdBoardDouble.Bound));
        await AssertNothingFollowsTheStartAsync(board);
    }

    private static bool TryStart(SdBoardDevice device)
    {
        try
        {
            device.StartStreaming();
            return true;
        }
        catch (SdCardBusyException)
        {
            return false;
        }
    }

    [Fact]
    public async Task StartStreaming_WhileTheConnectAsksTheBoard_IsReportedAndTheNextOneIsNotFollowedByAQuestion()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        var errors = new ConcurrentQueue<Exception>();
        device.ErrorOccurred += (_, e) => errors.Enqueue(e.Error);
        device.Disconnect();
        device.Connect();
        board.AnswersSdState = false;
        var connect = device.InitializeAsync();
        await board.Received("SYSTem:STORage:SD:ENAble?");

        device.StartStreaming();
        board.AnswersSdState = true;
        await connect.WaitAsync(SdBoardDouble.Bound);
        Assert.Contains(errors, error => error is SdCardBusyException);
        Assert.DoesNotContain(board.Commands, IsStart);

        device.StartStreaming();
        await AssertNothingFollowsTheStartAsync(board);
    }

    [Fact]
    public async Task StartStreaming_RefusedAheadOfAnSdLog_AsksNothingWhileTheLogRuns()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        device.Disconnect();
        device.Connect();
        await device.StartSdCardLoggingAsync("new.bin").WaitAsync(SdBoardDouble.Bound);
        var sent = board.Commands.Count;

        await ((IStreamingSessionHost)device).SwitchSdLoggingOffBeforeStartAsync(CancellationToken.None)
            .WaitAsync(SdBoardDouble.Bound);

        Assert.Empty(board.Commands.Skip(sent));
        Assert.True(board.SdEnabled);
    }

    /// <summary>Waits for the start, and then for what a question behind it would need to go out.</summary>
    private static async Task AssertNothingFollowsTheStartAsync(SdBoardDouble board)
    {
        await board.Received("SYSTem:StartStreamData");
        await Task.Delay(500);
        Assert.True(IsStart(board.Commands[^1]), string.Join(" | ", board.Commands));
    }
}
