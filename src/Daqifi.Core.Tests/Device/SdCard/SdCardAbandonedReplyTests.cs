using Daqifi.Core.Channel;
using Daqifi.Core.Device.SdCard;
using System;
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
}
