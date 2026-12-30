using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Device.SdCard;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// A 32 GB card, as sold, took 5.6 s to count its free space (firmware 3.10.0). The board says nothing until then.
/// </summary>
public class SdSlowFreeSpaceTests
{
    [Fact]
    public async Task ABoardThatCountsForSeconds_GivesTheStorage()
    {
        var board = new SdBoardDouble
        {
            IsUsbConnection = true,
            Answers = command =>
            {
                if (command != "SYSTem:STORage:SD:SPACe?") { return null; }
                Thread.Sleep(5600);
                return "31259656192,31259688960";
            }
        };
        await using var device = await board.ConnectInitializedDeviceAsync();

        var storage = await device.GetSdCardStorageAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(31259656192, storage.FreeBytes);
        Assert.Equal(31259688960, storage.TotalBytes);
    }

    /// <summary>
    /// The firmware planned as 3.11.0 refuses after 10 s and counts on, and refuses at once until it is done. So a
    /// retry can't work, and the caller has to know that a later question can.
    /// </summary>
    [Theory]
    [InlineData(5200, 1, "Ask again in 30 s")]
    [InlineData(0, 2, "The SD card storage query failed: -200")]
    public async Task ARefusalAfterSeconds_SaysThatTheBoardStillCounts(int refusedAfterMs, int questions, string message)
    {
        var isRefused = false;
        var isCounted = false;
        var board = new SdBoardDouble { IsUsbConnection = true };
        board.Answers = command =>
        {
            if (command == "SYSTem:STORage:SD:SPACe?")
            {
                if (isCounted) { return "63864569856,63864602624"; }
                Thread.Sleep(refusedAfterMs);
                isRefused = true;
                return "";
            }

            if (command != "SYSTem:ERRor?" || !isRefused) { return null; }
            isRefused = false;
            return "-200,\"Execution error\"";
        };
        await using var device = await board.ConnectInitializedDeviceAsync();

        var refusal = await Assert.ThrowsAsync<SdCardOperationException>(
            () => device.GetSdCardStorageAsync().WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Contains(message, refusal.Message);
        Assert.Contains("-200", refusal.LastScpiError);
        Assert.Equal(questions, board.Commands.Count(command => command == "SYSTem:STORage:SD:SPACe?"));

        isCounted = true;
        Assert.Equal(63864569856, (await device.GetSdCardStorageAsync().WaitAsync(TimeSpan.FromSeconds(30))).FreeBytes);
    }
}
