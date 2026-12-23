using Daqifi.Core.Device;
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
/// The rules of <see cref="SdRecordingProtectionTests"/> while the board is busy with its card.
/// </summary>
public class SdRecordingProtectionBusyCardTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StartStreaming_WhenTheBoardRefusesAndThenGetsFree_KeepsTheRecording(bool reconnect, bool synchronous)
    {
        // The board refuses SD:ENAble 0 while it sends a file. If the file ends right after that, it
        // takes the start that follows, with SD logging still on.
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        await CancelDownloadAsync(board, device);
        if (reconnect)
        {
            device.Disconnect();
            device.Connect();
        }

        board.EndsFileAfterRefusal = true;
        if (synchronous)
        {
            // It cannot ask the board, so it can be refused, and has the board asked then.
            var deadline = Environment.TickCount64 + (long)SdBoardDouble.Bound.TotalMilliseconds;
            while (!board.Commands.Any(IsStart))
            {
                Assert.True(Environment.TickCount64 < deadline, $"No start: {string.Join(" | ", board.Commands)}");
                try
                {
                    device.StartStreaming();
                }
                catch (SdCardBusyException)
                {
                    await Task.Delay(50);
                }
            }
        }
        else
        {
            await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);
        }

        await board.Received("SYSTem:StartStreamData");
        Assert.True(board.Refusals > 0);
        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.False(board.SdEnabled);
        Assert.True(device.IsStreaming);
    }

    [Fact]
    public async Task StartStreaming_HeldBackWhileTheCardIsBusy_IsNotSentAndIsReported()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        var errors = new ConcurrentQueue<Exception>();
        device.ErrorOccurred += (_, e) => errors.Enqueue(e.Error);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await CancelDownloadAsync(board, device);
        device.Disconnect();
        device.Connect();
        var operation = device.RunExclusiveAsync(async _ =>
        {
            entered.SetResult();
            await release.Task;
        });
        await entered.Task.WaitAsync(SdBoardDouble.Bound);

        device.StartStreaming();
        release.SetResult();
        await operation.WaitAsync(SdBoardDouble.Bound);

        Assert.True(SpinWait.SpinUntil(() => errors.Any(error => error is SdCardBusyException), SdBoardDouble.Bound));
        Assert.False(device.IsStreaming);
        Assert.DoesNotContain(board.Commands, IsStart);
    }

    [Fact]
    public async Task StartStreamingAsync_WhileTheCardStaysBusy_ThrowsAndStartsNothing()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        await CancelDownloadAsync(board, device);
        device.Disconnect();
        device.Connect();

        await Assert.ThrowsAsync<SdCardBusyException>(() => device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound));

        Assert.False(device.IsStreaming);
        Assert.DoesNotContain(board.Commands, IsStart);
        Assert.Equal(SdBoardDouble.Recording, board.Card);
    }

    [Fact]
    public async Task InitializeAsync_WhileTheCardIsBusy_ConnectsAndTheStartWaitsForTheCard()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        await CancelDownloadAsync(board, device);
        device.Disconnect();
        device.Connect();

        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.True(board.SdEnabled);
        Assert.Equal(DeviceState.Ready, device.State);
        Assert.Throws<SdCardBusyException>(device.StartStreaming);
        board.EndFile();
        await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);
        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.False(board.SdEnabled);
    }
}
