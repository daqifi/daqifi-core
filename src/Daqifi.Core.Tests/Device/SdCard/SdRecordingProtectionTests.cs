using Daqifi.Core.Communication;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Internal;
using Daqifi.Core.Device.SdCard;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// A live stream does not write over the last recording on the SD card, and starts although the board
/// was left with SD logging on.
/// </summary>
public class SdRecordingProtectionTests
{
    private const string FileName = "log.bin";

    #region Live stream start

    [Theory]
    [InlineData(StreamInterface.Usb)]
    [InlineData(StreamInterface.SdCard)]
    [InlineData(StreamInterface.All)]
    public async Task StartStreaming_OnABoardLeftWithSdLoggingOn_KeepsTheRecording(StreamInterface left)
    {
        // As another program can leave it after the connect. Core sent nothing that says so.
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        board.SdEnabled = true;
        board.Interface = left;

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.False(board.SdEnabled);
        Assert.Equal(StreamInterface.Usb, board.Interface);
        Assert.Equal(["SYSTem:STORage:SD:ENAble 0", "SYSTem:StartStreamData 100"], board.Commands);
    }

    [Fact]
    public async Task StartStreaming_EachTime_SwitchesSdLoggingOff()
    {
        // Another program can switch it on between two streams of this one.
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        device.StartStreaming();
        device.StopStreaming();
        await board.Received("SYSTem:StopStreamData");
        board.SdEnabled = true;

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData", times: 2);

        Assert.Equal(SdBoardDouble.Recording, board.Card);
    }

    [Fact]
    public async Task StartStreaming_HeldBackBehindAnOperation_SwitchesSdLoggingOffWhenItGoesOut()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = device.RunExclusiveAsync(async _ =>
        {
            entered.SetResult();
            await release.Task;
            device.Send(ScpiMessageProducer.EnableStorageSd);
        });
        await entered.Task.WaitAsync(SdBoardDouble.Bound);

        device.StartStreaming();
        Assert.Empty(board.Commands);
        release.SetResult();
        await operation.WaitAsync(SdBoardDouble.Bound);
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.Equal(
            ["SYSTem:STORage:SD:ENAble 1", "SYSTem:STORage:SD:ENAble 0", "SYSTem:StartStreamData 100"],
            board.Commands);
    }

    [Fact]
    public async Task StartStreaming_AfterTheCallerSelectedUsbAndSd_StreamsToBoth()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        device.Send(ScpiMessageProducer.EnableStorageSd);
        device.Send(ScpiMessageProducer.SetStreamInterface(StreamInterface.All));

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.NewLog, board.Card);
        Assert.Equal(StreamInterface.All, board.Interface);
        Assert.DoesNotContain("SYSTem:STORage:SD:ENAble 0", board.Commands);
    }

    [Fact]
    public async Task StartStreaming_AfterTheCallerWentBackToUsb_KeepsTheRecording()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        device.Send(ScpiMessageProducer.EnableStorageSd);
        device.Send(ScpiMessageProducer.SetStreamInterface(StreamInterface.All));
        device.Send(ScpiMessageProducer.SetStreamInterface(StreamInterface.Usb));

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.Recording, board.Card);
    }

    [Fact]
    public async Task StartStreaming_AfterAReconnect_DoesNotTrustTheInterfaceOfTheOldConnection()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        device.Send(ScpiMessageProducer.EnableStorageSd);
        device.Send(ScpiMessageProducer.SetStreamInterface(StreamInterface.All));
        await board.Received("SYSTem:STReam:INTerface 3");
        device.Disconnect();
        device.Connect();

        await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.Recording, board.Card);
    }

    [Fact]
    public async Task StartStreaming_AfterARawStopOfASdLogThatCoreStarted_KeepsTheRecording()
    {
        // The raw stop ends the log and restores nothing, so the board is left on SD logging. Core
        // selected the card for that log; the caller did not ask for it on this stream.
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        await device.StartSdCardLoggingAsync(FileName).WaitAsync(SdBoardDouble.Bound);
        await board.Received("SYSTem:StartStreamData");
        Assert.Equal(SdBoardDouble.NewLog, board.Card);
        device.Send(ScpiMessageProducer.StopStreaming);
        await board.Received("SYSTem:StopStreamData");
        board.Card = SdBoardDouble.Recording;

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData", times: 2);

        Assert.Equal(SdBoardDouble.Recording, board.Card);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_WhenTheBoardRefusesTheFileName_KeepsTheLastRecording()
    {
        var board = new SdBoardDouble { FindsCard = false };
        using var device = await board.ConnectInitializedDeviceAsync();

        await Assert.ThrowsAsync<SdCardLogStartRefusedException>(
            () => device.StartSdCardLoggingAsync("new.bin").WaitAsync(SdBoardDouble.Bound));

        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.DoesNotContain(board.Commands, command => command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal));
        await board.Received("SYSTem:COMMunicate:LAN:ENAbled 1");
        Assert.False(board.SdEnabled);
        Assert.False(board.IsStreaming);
        Assert.False(device.IsLoggingToSdCard);
        Assert.Equal(StreamInterface.Usb, board.Interface);
        Assert.Equal(0, board.QueuedErrors);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_StillWritesTheCard()
    {
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();

        await device.StartSdCardLoggingAsync(FileName).WaitAsync(SdBoardDouble.Bound);
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.NewLog, board.Card);
        Assert.Equal(StreamInterface.SdCard, board.Interface);
        Assert.DoesNotContain("SYSTem:STORage:SD:ENAble 0", board.Commands);
    }

    [Fact]
    public async Task StartStreaming_AfterUsbAndSdWereSelectedAndTheCardSwitchedOff_KeepsTheRecording()
    {
        // The board goes back to USB with the card, so a later SD operation does not mean both.
        var board = new SdBoardDouble();
        using var device = await board.ConnectInitializedDeviceAsync();
        device.PrepareSdInterface();
        device.Send(ScpiMessageProducer.SetStreamInterface(StreamInterface.All));
        device.StartStreaming();
        device.StopStreaming();
        device.PrepareWifiInterface();
        await board.Received("SYSTem:COMMunicate:LAN:ENAbled 1");
        board.Card = SdBoardDouble.Recording;
        device.PrepareSdInterface();

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData", times: 2);

        Assert.Equal(SdBoardDouble.Recording, board.Card);
    }

    #endregion

    #region Live stream start over WiFi

    [Theory]
    [InlineData("3.9.1", StreamInterface.Usb)]
    [InlineData("3.9.1", StreamInterface.Wifi)]
    [InlineData("3.9.1", StreamInterface.SdCard)]
    [InlineData("3.9.1", StreamInterface.All)]
    [InlineData("3.10.0", StreamInterface.Usb)]
    [InlineData("3.10.0", StreamInterface.Wifi)]
    [InlineData("3.10.0", StreamInterface.SdCard)]
    [InlineData("3.10.0", StreamInterface.All)]
    public async Task StartStreaming_OverWifiOnABoardLeftWithSdLoggingOn_StreamsAndKeepsTheRecording(
        string firmware, StreamInterface left)
    {
        var board = new SdBoardDouble { IsUsbConnection = false, Firmware = firmware };
        using var device = await board.ConnectInitializedDeviceAsync();
        board.SdEnabled = true;
        board.Interface = left;

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.True(board.IsStreaming);
        Assert.False(board.SdEnabled);
        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.Equal(
            ["SYSTem:STReam:INTerface 0", "SYSTem:STORage:SD:ENAble 0", "SYSTem:StartStreamData 100"],
            board.Commands);
        Assert.Equal(0, board.QueuedErrors);
    }

    [Theory]
    [InlineData("3.9.1")]
    [InlineData("3.10.0")]
    public async Task StartStreamingAsync_OverWifiOnABoardLeftWithSdLoggingOn_IsConfirmedAndAsksNothingAboutTheCard(string firmware)
    {
        var board = new SdBoardDouble { IsUsbConnection = false, Firmware = firmware };
        using var device = await board.ConnectInitializedDeviceAsync();
        board.SdEnabled = true;

        await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.True(device.IsStreaming);
        Assert.True(board.IsStreaming);

        // The start does not wait for an answer about the card: that would delay every start.
        var commands = board.Commands.ToList();
        Assert.Equal("SYSTem:STORage:SD:ENAble 0", commands[commands.FindIndex(IsStart) - 1]);
        Assert.DoesNotContain("SYSTem:STORage:SD:ENAble?", board.Commands);
    }

    [Theory]
    [InlineData("3.9.1", StreamInterface.SdCard)]
    [InlineData("3.9.1", StreamInterface.All)]
    [InlineData("3.10.0", StreamInterface.SdCard)]
    [InlineData("3.10.0", StreamInterface.All)]
    public async Task StartStreaming_OverWifiAfterTheCallerSelectedTheCard_WritesTheCard(
        string firmware, StreamInterface selected)
    {
        var board = new SdBoardDouble { IsUsbConnection = false, Firmware = firmware };
        using var device = await board.ConnectInitializedDeviceAsync();
        device.Send(ScpiMessageProducer.EnableStorageSd);
        device.Send(ScpiMessageProducer.SetStreamInterface(selected));

        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.NewLog, board.Card);
        Assert.Equal(selected, board.Interface);
        Assert.DoesNotContain("SYSTem:STORage:SD:ENAble 0", board.Commands);
    }

    [Fact]
    public async Task StartStreamingAsync_OverWifiWhileTheCardIsBusy_ReportsTheRefusalAndTheNextStartWorks()
    {
        // The board refuses to switch the card off, and then the start, because the card is on.
        var board = new SdBoardDouble
        {
            IsUsbConnection = false, Firmware = "3.10.0", EndsFileAfterRefusal = true,
        };
        using var device = await board.ConnectInitializedDeviceAsync();
        board.SdEnabled = true;
        board.BeginFile();

        var failure = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound));

        Assert.Equal(-221, failure.ErrorCode);
        Assert.False(device.IsStreaming);
        Assert.False(board.IsStreaming);

        await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.True(board.IsStreaming);
        Assert.Equal(SdBoardDouble.Recording, board.Card);
    }

    [Theory]
    [InlineData("3.9.1", true)]
    [InlineData("3.10.0", false)]
    public async Task StartStreamingAsync_OverWifiWhenOnlyTheSwitchOffIsRefused_IsConfirmed(string firmware, bool sdEnabled)
    {
        // Its error is the only one in the queue, and is not the start's.
        var board = new SdBoardDouble
        {
            IsUsbConnection = false, Firmware = firmware, EndsFileAfterRefusal = true, SdEnabled = sdEnabled,
        };
        using var device = await board.ConnectInitializedDeviceAsync();
        board.StreamingStateAnswers = 1;
        board.BeginFile();

        await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);

        // One answer is enough: each further question costs samples.
        Assert.Single(board.Commands, "SYSTem:StreamData?");
        Assert.Equal(1, board.Refusals);
        Assert.True(device.IsStreaming);
        Assert.True(board.IsStreaming);
    }

    [Theory]
    [InlineData("3.9.1", StreamInterface.SdCard, false)]
    [InlineData("3.9.1", StreamInterface.SdCard, true)]
    [InlineData("3.9.1", StreamInterface.All, false)]
    [InlineData("3.9.1", StreamInterface.All, true)]
    [InlineData("3.10.0", StreamInterface.SdCard, false)]
    [InlineData("3.10.0", StreamInterface.SdCard, true)]
    [InlineData("3.10.0", StreamInterface.All, false)]
    [InlineData("3.10.0", StreamInterface.All, true)]
    public async Task StartStreaming_OverWifiWhenTheCardGetsFreeAfterItsRefusal_KeepsTheRecording(
        string firmware, StreamInterface left, bool confirmed)
    {
        // SD logging stays on, and so would an interface that was left on the card.
        var board = new SdBoardDouble { IsUsbConnection = false, Firmware = firmware, EndsFileAfterRefusal = true };
        using var device = await board.ConnectInitializedDeviceAsync();
        board.SdEnabled = true;
        board.Interface = left;
        board.BeginFile();

        if (!confirmed)
        {
            device.StartStreaming();
        }
        else if (firmware == "3.9.1")
        {
            await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);
        }
        else
        {
            await Assert.ThrowsAsync<DeviceCommandFailedException>(
                () => device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound));
        }

        await board.Received("SYSTem:StartStreamData");
        Assert.Equal(1, board.Refusals);
        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.Equal(firmware == "3.9.1", board.IsStreaming);
    }

    [Fact]
    public async Task StartStreamingAsync_OverWifiWhenOnlyTheSwitchOffIsRefusedAndNoStateComes_CanStillBeStopped()
    {
        var board = new SdBoardDouble { IsUsbConnection = false, Firmware = "3.9.1", EndsFileAfterRefusal = true };
        using var device = await board.ConnectInitializedDeviceAsync();
        board.SdEnabled = true;
        board.StreamingStateAnswers = 0;
        board.BeginFile();

        // Nobody said whether the error was the start's, so it is not reported as a refusal.
        var exception = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound));

        Assert.Null(exception.ErrorCode);
        Assert.True(board.IsStreaming);
        Assert.True(device.IsStreaming);

        device.StopStreaming();

        await board.Received("SYSTem:StopStreamData");
        Assert.False(board.IsStreaming);
    }

    [Fact]
    public async Task StartStreamingAsync_OverWifiWhenTheCardStaysBusy_Throws()
    {
        var board = new SdBoardDouble { IsUsbConnection = false, Firmware = "3.9.1", SdEnabled = true };
        using var device = await board.ConnectInitializedDeviceAsync();
        board.BeginFile();

        var failure = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound));

        Assert.Equal(-200, failure.ErrorCode);
        Assert.False(device.IsStreaming);
    }

    #endregion

    #region Connect

    [Fact]
    public async Task InitializeAsync_OverUsb_SwitchesSdLoggingOffBeforeItReadsTheErrorQueue()
    {
        var board = new SdBoardDouble { SdEnabled = true, IsStreaming = true };
        using var device = board.ConnectDevice();

        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.False(board.SdEnabled);
        var commands = board.Commands;

        // Ahead of the error-queue drain, so that a refusal cannot fail the connect.
        Assert.Equal(
            ["SYSTem:StopStreamData", "SYSTem:STORage:SD:ENAble 0", "SYSTem:STORage:SD:ENAble?", "SYSTem:ERRor?"],
            commands.Take(4));
        Assert.Equal(2, commands.Count(command => command.Contains(":SD:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task InitializeAsync_OverWifi_SendsNoSdCommand()
    {
        var board = new SdBoardDouble { IsUsbConnection = false, SdEnabled = true };
        using var device = board.ConnectDevice();

        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.Contains("SYSTem:StopStreamData", board.Commands);
        Assert.DoesNotContain(board.Commands, command => command.Contains(":SD:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InitializeAsync_WhenObserving_LeavesSdLoggingAlone()
    {
        var board = new SdBoardDouble { SdEnabled = true, IsStreaming = true };
        using var device = board.ConnectDevice();
        device.PreserveActiveStream = true;

        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.True(board.SdEnabled);
        Assert.True(board.IsStreaming);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTheConnectionIsLost_SendsNothingAndTheNextConnectSwitchesSdOff()
    {
        var board = new SdBoardDouble();
        using var device = board.ConnectDevice();
        var download = device.DownloadSdCardFileAsync(FileName, new MemoryStream());
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(1000);
        board.Drop();
        await Assert.ThrowsAsync<SdCardTransferStalledException>(() => download.WaitAsync(SdBoardDouble.Bound));
        device.Disconnect();
        Assert.True(board.SdEnabled);
        Assert.DoesNotContain("SYSTem:STORage:SD:ENAble 0", board.Commands);

        board.EndFile();
        device.Connect();
        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.False(board.SdEnabled);
    }

    #endregion

    #region A board that is busy with its card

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

    [Theory]
    [InlineData("idle")]
    [InlineData("full disk")]
    [InlineData("cancel")]
    public async Task StartStreaming_CalledDuringADownloadThatThenFails_KeepsTheRecording(string end)
    {
        // The start waits for the download, and goes out in the moment that ends it.
        var board = new SdBoardDouble { EndsFileAfterRefusal = true };
        using var device = await board.ConnectInitializedDeviceAsync();
        using var cancel = new CancellationTokenSource();
        var options = new SdCardDownloadOptions { IdleTimeout = TimeSpan.FromMilliseconds(750) };
        var download = device.DownloadSdCardFileAsync(
            FileName, end == "full disk" ? new FullDiskStream() : new MemoryStream(), null, options, cancel.Token);
        await board.Received("SYSTem:STORage:SD:GET");
        device.StartStreaming();
        Assert.DoesNotContain(board.Commands, IsStart);
        board.SendFileBytes(1000);
        await Task.Delay(50);
        board.SendFileBytes(1000);
        if (end == "cancel")
        {
            cancel.Cancel();
        }

        await Assert.ThrowsAnyAsync<Exception>(() => download.WaitAsync(SdBoardDouble.Bound));
        await Task.Delay(1500);

        // Held back, or sent after the board had confirmed that the card is off.
        Assert.Equal(SdBoardDouble.Recording, board.Card);
        await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);
        await board.Received("SYSTem:StartStreamData");
        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.False(board.SdEnabled);
    }

    private sealed class FullDiskStream : MemoryStream
    {
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => throw new IOException("The disk is full.");

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => throw new IOException("The disk is full.");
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

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 50)]
    [InlineData(true, 1000)]
    public async Task StartStreaming_AfterACancelAndADisconnectAtOnce_KeepsTheRecording(bool async, int delayMs)
    {
        // The disconnect can come before the download has stopped the board, which then keeps SD on.
        var board = new SdBoardDouble { Firmware = "3.9.1", ListedSize = 7_500_000 };
        using var device = await board.ConnectInitializedDeviceAsync();
        await CancelDownloadAsync(board, device);
        await Task.Delay(delayMs);
        if (async)
        {
            await device.DisconnectAsync().WaitAsync(SdBoardDouble.Bound);
        }
        else
        {
            device.Disconnect();
        }

        if (board.IsSendingFile)
        {
            board.EndFile(withMarker: false);
        }

        device.Connect();
        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);
        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        Assert.Equal(SdBoardDouble.Recording, board.Card);
        Assert.True(device.IsStreaming);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadSdCardFileAsync_FailsAfterItPausedALiveStream_StartsTheStreamAgain(bool diskIsFull)
    {
        var board = new SdBoardDouble { Firmware = "3.9.1" };
        using var device = await board.ConnectInitializedDeviceAsync();
        await device.StartStreamingAsync().WaitAsync(SdBoardDouble.Bound);
        var download = device.DownloadSdCardFileAsync(FileName, diskIsFull ? new FullDiskStream() : new MemoryStream());
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(50);

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => download.WaitAsync(SdBoardDouble.Bound));

        Assert.IsType(diskIsFull ? typeof(IOException) : typeof(SdCardTransferStalledException), failure);
        await board.Received("SYSTem:StartStreamData", times: 2);
        Assert.True(device.IsStreaming);
        Assert.True(board.IsStreaming);
        Assert.Equal(SdBoardDouble.Recording, board.Card);
    }

    private static bool IsStart(string command) => command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal);

    private static async Task CancelDownloadAsync(SdBoardDouble board, SdBoardDevice device)
    {
        using var cancel = new CancellationTokenSource();
        var download = device.DownloadSdCardFileAsync(FileName, new MemoryStream(), null, cancel.Token);
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(1000);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(SdBoardDouble.Bound));
    }

    #endregion
}
