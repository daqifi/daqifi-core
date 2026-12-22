using Daqifi.Core.Channel;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// A download that ends before the file does leaves nothing of the file on the link, and puts the
/// board back as a complete one does (#1215).
/// </summary>
public class SdCardAbandonedReplyTests
{
    private const string FileName = "log.bin";
    private const int OldValue = 1111;
    private const int NewValue = 2222;

    [Fact]
    public async Task DownloadSdCardFileAsync_Cancelled_ReadsTheRestOfTheFileAndPutsTheBusBack()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        using var cancel = new CancellationTokenSource();
        var download = device.DownloadSdCardFileAsync(FileName, new MemoryStream(), null, cancel.Token);
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(1000);

        cancel.Cancel();

        // The caller does not wait for the rest.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(SdBoardDouble.Bound));
        for (var chunk = 0; chunk < 10; chunk++)
        {
            await Task.Delay(50);
            board.SendFileBytes(1000);
        }

        // The board refuses SD:ENAble 0 while it sends.
        Assert.DoesNotContain("SYSTem:STORage:SD:ENAble 0", board.Commands);
        board.EndFile();
        await board.Received("SYSTem:COMMunicate:LAN:ENAbled 1");

        Assert.False(board.SdEnabled);
        Assert.True(board.LanEnabled);
        Assert.Equal(0, board.Refusals);
        Assert.Equal(0, board.UnreadBytes);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_CancelledAndThenALiveStream_KeepsTheRecording()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        using var cancel = new CancellationTokenSource();
        var download = device.DownloadSdCardFileAsync(FileName, new MemoryStream(), null, cancel.Token);
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(1000);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(SdBoardDouble.Bound));

        device.StartStreaming();
        board.SendFileBytes(1000);
        board.EndFile();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.Equal(0, board.UnreadBytes);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_RightAfterACancelledOne_WaitsForItAndSucceeds()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        using var cancel = new CancellationTokenSource();
        var cancelled = device.DownloadSdCardFileAsync(FileName, new MemoryStream(), null, cancel.Token);
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(1000);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(SdBoardDouble.Bound));

        using var destination = new MemoryStream();
        var next = device.DownloadSdCardFileAsync(FileName, destination);
        await Task.Delay(300);
        Assert.False(next.IsCompleted, "the next download did not wait for the cancelled one.");
        board.EndFile();
        await board.Received("SYSTem:STORage:SD:GET", times: 2);
        board.SendFileBytes(10);
        board.EndFile();
        await next.WaitAsync(SdBoardDouble.Bound);

        Assert.Equal(new string('x', 10), Encoding.ASCII.GetString(destination.ToArray()));
        await board.Received("SYSTem:COMMunicate:LAN:ENAbled 1", times: 2);
        Assert.False(board.SdEnabled);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTheDestinationFails_PutsTheBusBackAfterTheRestOfTheFile()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        var download = device.DownloadSdCardFileAsync(FileName, new FullDiskStream());
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(1000);
        await Task.Delay(100);
        board.SendFileBytes(1000);
        board.EndFile();

        var failure = await Assert.ThrowsAsync<IOException>(() => download.WaitAsync(SdBoardDouble.Bound));

        Assert.Equal(FullDiskStream.Message, failure.Message);
        await board.Received("SYSTem:COMMunicate:LAN:ENAbled 1");
        Assert.False(board.SdEnabled);
        Assert.Equal(0, board.Refusals);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_CancelledAndThenALiveStream_GivesNoSampleOfTheOldFile()
    {
        // The rest of the file holds the same frames as a live stream, and came out as its first
        // samples: 45,146 rows on a real board (#1215).
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        var channel = device.Channels.First(candidate => candidate.Type == ChannelType.Analog);
        device.EnableChannel(channel);
        var samples = new List<int>();
        channel.SampleReceived += (_, e) =>
        {
            lock (samples)
            {
                samples.Add(e.Sample.RawValue ?? -1);
            }
        };
        using var cancel = new CancellationTokenSource();
        var download = device.DownloadSdCardFileAsync(FileName, new MemoryStream(), null, cancel.Token);
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendSamples(OldValue, 5);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(SdBoardDouble.Bound));
        await Task.Delay(300);

        // The start waits. A pause of the board, longer than the quiet window, is not the end.
        var start = device.StartStreamingAsync();
        board.SendSamples(OldValue, 20);
        await Task.Delay(SdCardFileReceiver.DiscardQuietWindow * 3);
        board.SendSamples(OldValue, 20);

        // Nor is the text of the marker, inside the file or as the last thing before the pause.
        foreach (var content in new[] { "__END_OF_FILE__abc", "__END_OF_FILE__" })
        {
            board.SendFileText(content);
            await Task.Delay(SdCardFileReceiver.DiscardQuietWindow * 5);
            board.SendSamples(OldValue, 20);
        }

        Assert.DoesNotContain(board.Commands, command => command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal));
        board.EndFile();
        await board.Received("SYSTem:StartStreamData");
        await start.WaitAsync(SdBoardDouble.Bound);
        for (var batch = 0; batch < 20; batch++)
        {
            board.SendSamples(NewValue, 5);
            await Task.Delay(20);
        }

        lock (samples)
        {
            Assert.Contains(NewValue, samples);
            Assert.DoesNotContain(OldValue, samples);
        }
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_CancelledAndTheReplyEndsWithNoMarker_AsksTheBoardAndGoesOn()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        using var cancel = new CancellationTokenSource();
        var download = device.DownloadSdCardFileAsync(FileName, new MemoryStream(), null, cancel.Token);
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(1000);
        board.EndFile(withMarker: false);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(SdBoardDouble.Bound));

        await board.Received("SYSTem:COMMunicate:LAN:ENAbled 1");

        Assert.False(board.SdEnabled);
        Assert.True(device.IsConnected);
        Assert.Equal(0, board.UnreadBytes);
    }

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

    [Theory]
    [InlineData("__END_OF_FILE__", 1001, false)]
    [InlineData("__END_OF_FILE__\r\n", 1001, false)]
    [InlineData("__END_OF_FILE__\r\n", 1000, true)]
    [InlineData("__TRANSFER_ERROR__", 1001, false)]
    [InlineData("__TRANSFER_ERROR__", 1000, true)]
    public async Task DiscardRestOfReplyAsync_WithNothingToAsk_TakesNoMarkerInsideTheListedSize(
        string marker, int listedSize, bool ends)
    {
        // However long the board pauses after it.
        var board = new SdBoardDouble();
        var receiver = new SdCardFileReceiver(board, zeroLengthReadMeansClosed: false);
        board.SendFileBytes(1000);
        await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => receiver.ReceiveAsync(new MemoryStream(), FileName, listedFileSizeBytes: listedSize).WaitAsync(SdBoardDouble.Bound));
        board.SendFileText(marker);

        Assert.Equal(ends, await receiver.DiscardRestOfReplyAsync(null, null, SdBoardDouble.Bound, () => true)
            .WaitAsync(SdBoardDouble.Bound));
    }

    [Fact]
    public async Task DiscardRestOfReplyAsync_WithNothingToAsk_WaitsForTheMarker()
    {
        // As over WiFi, where an SD command during a stalled reply can silence the board.
        var board = new SdBoardDouble();
        var receiver = new SdCardFileReceiver(board, zeroLengthReadMeansClosed: false);
        board.SendFileBytes(1000);
        var discard = receiver.DiscardRestOfReplyAsync(null, null, SdBoardDouble.Bound, () => true);
        await Task.Delay(SdCardFileReceiver.DiscardQuietWindow * 3);
        Assert.False(discard.IsCompleted, "a pause was taken for the end of the file.");
        board.SendFileText("__END_OF_FILE__abc");
        await Task.Delay(SdCardFileReceiver.DiscardQuietWindow * 3);
        Assert.False(discard.IsCompleted, "content was taken for the end of the file.");
        board.EndFile();

        Assert.True(await discard.WaitAsync(SdBoardDouble.Bound));
        Assert.Empty(board.Commands);
        Assert.Equal(0, board.UnreadBytes);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTheDestinationFailsInALongFile_ReportsItBeforeTheFileEnds()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        var download = device.DownloadSdCardFileAsync(FileName, new FullDiskStream());
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(1000);

        while (!download.IsCompleted)
        {
            board.SendFileBytes(100);
            await Task.Delay(50);
        }

        var failure = await Assert.ThrowsAsync<IOException>(() => download);
        Assert.Equal(FullDiskStream.Message, failure.Message);
        Assert.DoesNotContain("SYSTem:STORage:SD:ENAble 0", board.Commands);
        board.EndFile();
        await board.Received("SYSTem:COMMunicate:LAN:ENAbled 1");
        Assert.False(board.SdEnabled);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_CancelledOnFirmwareThatCanStop_StopsTheBoard()
    {
        var board = new SdBoardDouble { Firmware = "3.9.1" };
        using var device = await board.ConnectInitializedDeviceAsync();
        using var cancel = new CancellationTokenSource();
        var download = device.DownloadSdCardFileAsync(FileName, new MemoryStream(), null, cancel.Token);
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(1000);
        Assert.DoesNotContain("SYSTem:STORage:SD:ABORt", board.Commands);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(SdBoardDouble.Bound));

        // This board never ends the file on its own.
        var start = device.StartStreamingAsync();
        await board.Received("SYSTem:StartStreamData");
        await start.WaitAsync(SdBoardDouble.Bound);

        // The board has dealt with the last one before it says that the card is off, so none can
        // meet the next transfer.
        var commands = board.Commands.ToList();
        Assert.True(commands.LastIndexOf("SYSTem:STORage:SD:ABORt") < commands.IndexOf("SYSTem:STORage:SD:ENAble?"));
        Assert.Equal(0, board.QueuedErrors);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTheBoardMissesTheFirstAbort_StopsItWithTheNext()
    {
        // As when it comes before the board has begun to send, which clears it. A board sends no
        // answer to a question that directly follows one, so none may.
        var board = new SdBoardDouble { Firmware = "3.9.1", MissedAborts = 1 };
        using var device = await board.ConnectInitializedDeviceAsync();
        using var cancel = new CancellationTokenSource();
        var download = device.DownloadSdCardFileAsync(FileName, new MemoryStream(), null, cancel.Token);
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(1000);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(SdBoardDouble.Bound));

        await board.Received("SYSTem:COMMunicate:LAN:ENAbled 1");

        var commands = board.Commands.ToList();
        Assert.Equal(2, commands.Count(command => command == "SYSTem:STORage:SD:ABORt"));
        Assert.True(device.IsConnected);
        Assert.False(board.SdEnabled);
    }

    [Theory]
    [InlineData("3.4.4", false)]
    [InlineData("3.9.1", true)]
    public async Task DownloadSdCardFileAsync_Complete_SendsNoAbort(string firmware, bool aborts)
    {
        var board = new SdBoardDouble { Firmware = firmware };
        using var device = await board.ConnectInitializedDeviceAsync();
        Assert.Equal(aborts, device.Supports(DeviceFeature.SdTransferAbort));
        var download = device.DownloadSdCardFileAsync(FileName, new MemoryStream());
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(1000);
        board.EndFile();
        await download.WaitAsync(SdBoardDouble.Bound);

        await device.StartSdCardLoggingAsync("new.bin").WaitAsync(SdBoardDouble.Bound);

        Assert.DoesNotContain("SYSTem:STORage:SD:ABORt", board.Commands);
    }

    internal sealed class FullDiskStream : MemoryStream
    {
        public const string Message = "The disk is full.";

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => throw new IOException(Message);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => throw new IOException(Message);
    }
}
