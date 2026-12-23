using Daqifi.Core.Device;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// The rules of <see cref="SdCardAbandonedReplyTests"/> when the connection ends, or has to, before
/// the reply does.
/// </summary>
public class SdCardAbandonedReplyConnectionTests
{
    private const string FileName = "log.bin";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DownloadSdCardFileAsync_CancelledAndTheBoardStaysQuietInTheFile_ClosesTheConnection(bool answers)
    {
        // Whether it says that it is still busy, or says nothing.
        var board = new SdBoardDouble { AnswersSdState = answers };
        using var device = await board.ConnectInitializedDeviceAsync();
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.ErrorOccurred += (_, e) =>
        {
            if (e.Error.Message.Contains("Connect the device again", StringComparison.Ordinal))
            {
                reported.TrySetResult();
            }
        };
        using var cancel = new CancellationTokenSource();
        var download = device.DownloadSdCardFileAsync(FileName, new MemoryStream(), null, cancel.Token);
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(1000);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(SdBoardDouble.Bound));

        // What is asked meanwhile waits, and then fails: it does not hang.
        await Assert.ThrowsAnyAsync<DeviceNotConnectedException>(
            () => device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound));

        Assert.Equal(DeviceState.Lost, device.State);
        Assert.False(board.IsConnected);
        await reported.Task.WaitAsync(SdBoardDouble.Bound);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_CancelledAndThenDisconnected_ReportsNoErrorAndConnectsAgain()
    {
        // The caller closes the port under the discard. That is no link that failed.
        var board = new SdBoardDouble { Firmware = "3.9.1", ClosingTakes = TimeSpan.FromMilliseconds(200) };
        using var device = await board.ConnectInitializedDeviceAsync();
        var errors = new ConcurrentQueue<Exception>();
        var states = new ConcurrentQueue<DeviceState>();
        device.ErrorOccurred += (_, e) => errors.Enqueue(e.Error);
        device.StateChanged += (_, e) => states.Enqueue(e.CurrentState);
        using var cancel = new CancellationTokenSource();
        var download = device.DownloadSdCardFileAsync(FileName, new MemoryStream(), null, cancel.Token);
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(1000);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(SdBoardDouble.Bound));

        device.Disconnect();
        device.Connect();
        await Task.Delay(1000);

        Assert.Empty(errors);
        Assert.DoesNotContain(DeviceState.Lost, states);
        Assert.True(device.IsConnected);
        Assert.True(board.IsConnected);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTheErrorHandlerConnectsAgain_LeavesThatConnectionOpen()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        var connectedAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.ErrorOccurred += (_, e) =>
        {
            if (e.Error.Message.Contains("Connect the device again", StringComparison.Ordinal))
            {
                device.Disconnect();
                device.Connect();
                connectedAgain.SetResult();
            }
        };
        using var cancel = new CancellationTokenSource();
        var download = device.DownloadSdCardFileAsync(FileName, new MemoryStream(), null, cancel.Token);
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(1000);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(SdBoardDouble.Bound));

        await connectedAgain.Task.WaitAsync(SdBoardDouble.Bound);
        await Task.Delay(500);

        Assert.True(board.IsConnected);
        Assert.True(device.IsConnected);
    }
}
