using System;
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
    /// The firmware planned as 3.11.0 refuses after 10 s and counts on, and refuses at once until it is done. So the
    /// retry fails too, and the caller has to know that a later question can work.
    /// </summary>
    [Theory]
    [InlineData(5200, "-200,\"Execution error\"", "Ask again in 30 s")]
    [InlineData(0, "-200,\"Execution error\"", "The SD card storage query failed: -200")]
    [InlineData(5200, "-221,\"Settings conflict\"", "The SD card storage query failed: -221")]
    public async Task ABoardThatRefusesTwice_SaysWhetherItCanStillBeCounting(int firstRefusalAfterMs, string error, string message)
    {
        var board = BoardThatRefuses(times: 2, firstRefusalAfterMs, error, "3.11.0");
        await using var device = await board.ConnectInitializedDeviceAsync();

        var refusal = await Assert.ThrowsAsync<SdCardOperationException>(
            () => device.GetSdCardStorageAsync().WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Contains(message, refusal.Message);
        Assert.Contains(error, refusal.LastScpiError);
        Assert.Equal(4096, (await device.GetSdCardStorageAsync().WaitAsync(TimeSpan.FromSeconds(30))).TotalBytes);
    }

    /// <summary>A late refusal can have another reason, and then the retry works.</summary>
    [Theory]
    [InlineData("3.10.0", "-200,\"Execution error\"")]
    [InlineData("3.11.0", "-221,\"Settings conflict\"")]
    public async Task ALateRefusal_IsAskedAgain(string firmware, string error)
    {
        var board = BoardThatRefuses(times: 1, 5200, error, firmware);
        await using var device = await board.ConnectInitializedDeviceAsync();

        var storage = await device.GetSdCardStorageAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1024, storage.FreeBytes);
    }

    private static SdBoardDouble BoardThatRefuses(int times, int firstRefusalAfterMs, string error, string firmware)
    {
        var isRefused = false;
        var delay = firstRefusalAfterMs;
        return new SdBoardDouble
        {
            IsUsbConnection = true,
            Firmware = firmware,
            Answers = command =>
            {
                if (command == "SYSTem:STORage:SD:SPACe?")
                {
                    if (times-- <= 0) { return "1024,4096"; }
                    Thread.Sleep(delay);
                    delay = 0;
                    isRefused = true;
                    return "";
                }

                if (command != "SYSTem:ERRor?" || !isRefused) { return null; }
                isRefused = false;
                return error;
            }
        };
    }
}
