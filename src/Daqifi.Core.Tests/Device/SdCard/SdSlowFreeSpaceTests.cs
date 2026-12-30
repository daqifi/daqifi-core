using System;
using System.Threading;
using System.Threading.Tasks;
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
}
