using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.SdCard;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>What the board gets after a download that ended before the file did (#1215).</summary>
public class SdCardTransferEndsTests
{
    private const string FileName = "log.bin";

    public enum End
    {
        Cancelled,
        QuietInTheFile,
        QuietBeforeTheFile,
        FullDisk,
        MarkerTextInTheFile,
        ErrorTextInTheFile,
    }

    public static TheoryData<End, string> EndsAndFirmware()
    {
        var cases = new TheoryData<End, string>();
        foreach (var end in Enum.GetValues<End>())
        {
            cases.Add(end, "3.4.4");
            cases.Add(end, "3.9.1");
        }

        return cases;
    }

    /// <summary>
    /// Each way in which a download can end before the file does, against each command that can come
    /// next: none reaches the board while it sends the file, or finds bytes of the file unread.
    /// </summary>
    [Theory]
    [MemberData(nameof(EndsAndFirmware))]
    public async Task EndedBeforeTheFile_LetsNoCommandInUntilTheBoardIsDone(End end, string firmware)
    {
        var nextCommands = new Dictionary<string, Func<SdBoardDevice, Task>>
        {
            ["SYSTem:STORage:SD:GET"] = device => device.DownloadSdCardFileAsync(FileName, new MemoryStream()),
            ["SYSTem:STORage:SD:LIS"] = device => device.GetSdCardFilesAsync(),
            ["SYSTem:STORage:SD:DEL"] = device => device.DeleteSdCardFileAsync(FileName),
            ["SYSTem:StartStreamData"] = device => device.StartStreamingAsync(),
            ["SYSTem:STORage:SD:FILE"] = device => device.StartSdCardLoggingAsync("new.bin"),
            ["SYSTem:COMMunicate:LAN:APPLY"] = device =>
            {
                device.Send(new ScpiMessage("SYSTem:COMMunicate:LAN:APPLY"));
                return Task.CompletedTask;
            },
        };

        await Task.WhenAll(nextCommands.Select(next => Verify(next.Key, next.Value)));

        async Task Verify(string command, Func<SdBoardDevice, Task> next)
        {
            var board = new SdBoardDouble { Firmware = firmware, ListedSize = 9000 };
            using var device = await board.ConnectInitializedDeviceAsync();
            if (end == End.MarkerTextInTheFile)
            {
                await device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound);
            }

            var listings = board.Commands.Count(sent => sent.StartsWith(command, StringComparison.Ordinal));
            using var cancel = new CancellationTokenSource();
            var options = new SdCardDownloadOptions
            {
                IdleTimeout = end is End.QuietInTheFile or End.QuietBeforeTheFile ? TimeSpan.FromMilliseconds(300) : null,
            };
            var download = device.DownloadSdCardFileAsync(
                FileName, end == End.FullDisk ? new FullDiskStream() : new MemoryStream(), null, options, cancel.Token);
            await board.Received("SYSTem:STORage:SD:GET");
            if (end != End.QuietBeforeTheFile)
            {
                board.SendFileBytes(1000);
            }

            if (end == End.MarkerTextInTheFile)
            {
                board.SendFileText("__END_OF_FILE__");
            }

            if (end == End.ErrorTextInTheFile)
            {
                board.SendFileText("__TRANSFER_ERROR__");
            }

            if (end == End.Cancelled)
            {
                cancel.Cancel();
            }

            var file = Task.Run(async () =>
            {
                await Task.Delay(end == End.Cancelled ? 0 : 1200);
                for (var part = 0; part < 2; part++)
                {
                    for (var chunk = 0; chunk < 5 && board.TrySendFileBytes(100); chunk++)
                    {
                        await Task.Delay(20);
                    }

                    await Task.Delay(SdCardFileReceiver.DiscardQuietWindow * 1.4);
                }

                if (board.IsSendingFile)
                {
                    board.EndFile();
                }
            });

            await Assert.ThrowsAnyAsync<Exception>(() => download.WaitAsync(SdBoardDouble.Bound));
            var following = next(device);
            await board.Received(command, times: listings + (command == "SYSTem:STORage:SD:GET" ? 2 : 1));

            // Before the file has begun, Core reads the error queue to learn why (#1171).
            Assert.Equal([], board.CommandsInsideAFile.Where(sent => sent != "SYSTem:ERRor?"));
            Assert.Equal(0, board.QueuedErrors);
            Assert.Equal(SdBoardDouble.Recording, board.Card);
            Assert.True(device.IsConnected);
            await file;
            board.EndFile();

            // This board does not answer each of them, and that is not the matter here.
            _ = following.ContinueWith(ended => _ = ended.Exception, TaskScheduler.Default);
        }
    }
}
