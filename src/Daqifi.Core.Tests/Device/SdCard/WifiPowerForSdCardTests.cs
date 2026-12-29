using Daqifi.Core.Communication;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Tests.TestSupport;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// The WiFi module shares a bus with the SD card, and a card can fail during a log while the module uses
/// an existing network. So that module is off during a log, and only then.
/// </summary>
public class WifiPowerForSdCardTests
{
    private const string PowerOff = "SYSTem:COMMunicate:LAN:POWer 0";
    private const string PowerOn = "SYSTem:COMMunicate:LAN:POWer 1";

    [Fact]
    public async Task Log_HasTheWifiModuleOffFromBeforeTheCardIsUsed_UntilTheLogHasEnded()
    {
        var board = new SdBoardDouble { Firmware = "3.10.0" };
        using var device = await board.ConnectInitializedDeviceAsync();

        var recording = await StartAsync(device);

        Assert.True(recording.WifiIsOff);
        Assert.False(board.WifiHasPower);
        var commands = board.Commands.ToList();
        Assert.True(commands.IndexOf(PowerOff) < commands.IndexOf("SYSTem:STORage:SD:ENAble 1"));

        await StopAsync(device);

        await board.Received(PowerOn);
        Assert.True(board.WifiHasPower);
        Assert.Equal(1, board.Commands.Count(command => command == PowerOn));
        Assert.Equal(0, board.QueuedErrors);
    }

    /// <summary>LAN:ENAbled 0 does not stop the module, and the card failed all the same.</summary>
    [Theory]
    [InlineData("3.7.2", true, 1, 0)]
    [InlineData("3.10.0", true, 1, 0)]
    [InlineData("3.10.0", false, 1, 1)]
    // The access point is set, but not applied yet.
    [InlineData("3.10.0", true, 4, 1)]
    public async Task Log_WhenTheBoardIsOnANetworkOrSetUpForOne_HasTheModuleOff(
        string firmware, bool isEnabled, int mode, int activeMode)
    {
        var board = new SdBoardDouble
        {
            Firmware = firmware, LanEnabled = isEnabled, WifiMode = mode, ActiveWifiMode = activeMode,
        };
        using var device = await board.ConnectInitializedDeviceAsync();

        Assert.True((await StartAsync(device)).WifiIsOff);
        await StopAsync(device);

        await board.Received(PowerOn);
        Assert.True(board.WifiHasPower);
    }

    [Theory]
    [InlineData("firmware 3.7.1")]
    [InlineData("switched off by the program")]
    [InlineData("own access point")]
    [InlineData("WiFi never started")]
    [InlineData("module without power")]
    [InlineData("no answer")]
    public async Task Log_WhenTheModuleUsesNoNetworkOrIsNotToBeTouched_LeavesTheModuleAlone(string because)
    {
        var board = new SdBoardDouble
        {
            Firmware = because == "firmware 3.7.1" ? "3.7.1" : "3.10.0",
            LanEnabled = because != "WiFi never started",
            WifiMode = because == "own access point" ? 4 : 1,
            ActiveWifiMode = because switch { "own access point" => 4, "WiFi never started" => 0, _ => 1 },
            WifiHasPower = because != "module without power",
            Answers = command =>
                because == "no answer" && command.StartsWith(SdBoardDouble.WifiPowerQuestion, StringComparison.Ordinal) ? string.Empty : null,
        };
        using var device = await board.ConnectInitializedDeviceAsync();
        device.TurnsWifiOffForSdCard = because != "switched off by the program";

        var recording = await StartAsync(device);
        Assert.True(device.IsLoggingToSdCard);
        await StopAsync(device);
        await board.Received("SYSTem:COMMunicate:LAN:ENAbled 1");

        Assert.False(recording.WifiIsOff);
        Assert.DoesNotContain(board.Commands, command => command is PowerOff or PowerOn);
    }

    [Fact]
    public async Task Log_WhenTheBoardRefusesToSwitchTheModuleOff_StartsAllTheSame()
    {
        var board = new SdBoardDouble
        {
            Firmware = "3.10.0",
            Answers = command => command == PowerOff ? "**ERROR: -200, \"Execution error\"" : null,
        };
        using var device = await board.ConnectInitializedDeviceAsync();

        var recording = await StartAsync(device);

        Assert.True(device.IsLoggingToSdCard);
        Assert.False(recording.WifiIsOff);
    }

    [Fact]
    public async Task StartThatTheBoardRefuses_SwitchesTheModuleOnAgain()
    {
        var board = new SdBoardDouble { Firmware = "3.10.0", FindsCard = false };
        using var device = await board.ConnectInitializedDeviceAsync();

        await Assert.ThrowsAsync<SdCardLogStartRefusedException>(() => StartAsync(device));

        await board.Received(PowerOn);
        Assert.Contains(PowerOff, board.Commands);
        Assert.True(board.WifiHasPower);
    }

    [Fact]
    public async Task StartCancelledWhileTheModuleGoesDown_SwitchesItOnAgain()
    {
        var board = new SdBoardDouble { Firmware = "3.10.0" };
        using var device = await board.ConnectInitializedDeviceAsync();
        device.WifiGoesDownWithin = Timeout.InfiniteTimeSpan;
        using var cancellation = new CancellationTokenSource();

        var start = device.StartSdCardLoggingAsync("own.bin", cancellationToken: cancellation.Token);
        await board.Received(PowerOff);
        Assert.DoesNotContain("SYSTem:STORage:SD:ENAble 1", board.Commands);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(SdBoardDouble.Bound));
        await board.Received(PowerOn);
        Assert.True(board.WifiHasPower);
    }

    /// <summary>The board refuses the command during a stream, and the stream is not ours to end.</summary>
    [Fact]
    public async Task LogThatAnotherClientEnded_KeepsTheModuleOff_UntilTheNextLogEnds()
    {
        var board = new SdBoardDouble { Firmware = "3.10.1" };
        using var device = await board.ConnectInitializedDeviceAsync();
        await StartAsync(device);
        board.SdEnabled = false;
        board.Interface = StreamInterface.Wifi;

        await StopAsync(device);
        Assert.True(board.IsStreaming);
        Assert.DoesNotContain(PowerOn, board.Commands);

        board.IsStreaming = false;
        Assert.True((await StartAsync(device)).WifiIsOff);
        await StopAsync(device);

        await board.Received(PowerOn);
        Assert.True(board.WifiHasPower);
    }

    /// <summary>Another board can be on the port after a reconnect, and its WiFi is off for a reason of its own.</summary>
    [Theory]
    [InlineData(1234, true)]
    [InlineData(5678, false)]
    [InlineData(0, false)]
    public async Task ConnectionThatEndsDuringTheLog_SwitchesTheModuleOnAgain_OnlyOnTheSameBoard(
        int nextSerialNumber, bool isSwitchedOn)
    {
        var board = new SdBoardDouble { Firmware = "3.10.0" };
        using var device = await board.ConnectInitializedDeviceAsync();
        await StartAsync(device);
        await device.DisconnectAsync().WaitAsync(SdBoardDouble.Bound);
        Assert.False(board.WifiHasPower);
        board.SerialNumber = (ulong)nextSerialNumber;

        await device.ConnectAsync().WaitAsync(SdBoardDouble.Bound);
        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);
        await device.DisconnectAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.False(board.IsStreaming);
        Assert.Equal(isSwitchedOn, board.WifiHasPower);
        Assert.Equal(isSwitchedOn ? 1 : 0, board.Commands.Count(command => command == PowerOn));

        // The first board gets it later, when it is back.
        board.SerialNumber = 1234;
        await device.ConnectAsync().WaitAsync(SdBoardDouble.Bound);
        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);
        await board.Received(PowerOn);
        Assert.Equal(1, board.Commands.Count(command => command == PowerOn));
    }

    /// <summary>Each board gets its own WiFi back, also when the second one uses its card in between.</summary>
    [Fact]
    public async Task SecondBoardThatListsItsCard_DoesNotTakeThePowerThatTheFirstIsOwed()
    {
        var board = new SdBoardDouble { Firmware = "3.10.0" };
        using var device = await board.ConnectInitializedDeviceAsync();
        await StartAsync(device);
        await device.DisconnectAsync().WaitAsync(SdBoardDouble.Bound);

        board.SerialNumber = 5678;
        board.WifiHasPower = true;
        board.LanEnabled = true;
        await device.ConnectAsync().WaitAsync(SdBoardDouble.Bound);
        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);
        // The status of the board double always names an older firmware.
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = board.Firmware });
        await device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound);
        await device.DisconnectAsync().WaitAsync(SdBoardDouble.Bound);
        Assert.Equal(1, board.Commands.Count(command => command == PowerOn));

        board.SerialNumber = 1234;
        board.WifiHasPower = false;
        await device.ConnectAsync().WaitAsync(SdBoardDouble.Bound);
        await device.InitializeAsync().WaitAsync(SdBoardDouble.Bound);
        await device.DisconnectAsync().WaitAsync(SdBoardDouble.Bound);

        Assert.True(board.WifiHasPower);
        Assert.Equal(2, board.Commands.Count(command => command == PowerOn));
    }

    /// <summary>The time of the first list is over while the caller has the device, and a second list follows.</summary>
    [Fact]
    public async Task TimerOfAnEarlierList_ThatWaitedForTheOperationOfTheCaller_DoesNotSwitchTheModuleOn()
    {
        var board = new SdBoardDouble { Firmware = "3.10.0" };
        using var device = await board.ConnectInitializedDeviceAsync();
        device.WifiComesBackAfter = TimeSpan.FromMilliseconds(1);

        await device.RunExclusiveAsync(async _ =>
        {
            await device.GetSdCardFilesAsync();
            device.WifiComesBackAfter = TimeSpan.FromHours(1);
            // It takes much longer than the time of the first timer.
            await device.GetSdCardFilesAsync();
        }).WaitAsync(SdBoardDouble.Bound);

        // Behind the callback, which has waited for the lock since the first list.
        await device.RunExclusiveAsync(_ => Task.CompletedTask).WaitAsync(SdBoardDouble.Bound);
        await device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound);
        Assert.DoesNotContain(PowerOn, board.Commands);
        Assert.False(board.WifiHasPower);
    }

    [Fact]
    public async Task LogAfterTheProgramChoseToKeepWifiOn_StartsWithTheModuleOnAgain()
    {
        var board = new SdBoardDouble { Firmware = "3.10.0" };
        using var device = await board.ConnectInitializedDeviceAsync();
        device.WifiComesBackAfter = TimeSpan.FromHours(1);
        await device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound);
        Assert.False(board.WifiHasPower);

        device.TurnsWifiOffForSdCard = false;
        var recording = await StartAsync(device);

        Assert.False(recording.WifiIsOff);
        Assert.True(board.WifiHasPower);
        Assert.True(device.IsLoggingToSdCard);
    }

    /// <summary>A module that starts disturbs the list and the downloads that follow a log.</summary>
    [Fact]
    public async Task ListAndDeleteAfterALog_KeepTheModuleOff_AndItComesBackOnceAfterTheLast()
    {
        var board = new SdBoardDouble { Firmware = "3.10.0" };
        using var device = await board.ConnectInitializedDeviceAsync();
        device.WifiComesBackAfter = TimeSpan.FromSeconds(1);
        await StartAsync(device);

        await StopAsync(device);
        await device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound);
        await device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound);
        Assert.DoesNotContain(PowerOn, board.Commands);

        await board.Received(PowerOn);
        Assert.Equal(1, board.Commands.Count(command => command == PowerOff));
        Assert.Equal(1, board.Commands.Count(command => command == PowerOn));
        var commands = board.Commands.ToList();
        Assert.True(commands.IndexOf(PowerOn) > commands.FindLastIndex(command => command.Contains("SD:LIS", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task Listing_HasTheModuleOff()
    {
        var board = new SdBoardDouble { Firmware = "3.10.0" };
        using var device = await board.ConnectInitializedDeviceAsync();

        Assert.NotEmpty(await device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound));

        await board.Received(PowerOn);
        var commands = board.Commands.ToList();
        var list = commands.FindIndex(command => command.Contains("SD:LIS", StringComparison.OrdinalIgnoreCase));
        Assert.InRange(list, commands.IndexOf(PowerOff) + 1, commands.IndexOf(PowerOn) - 1);
    }

    /// <summary>The board refuses the command during the stream, and nothing gives the power back at a disconnect.</summary>
    [Theory]
    [InlineData("a live stream starts")]
    [InlineData("the caller disconnects")]
    [InlineData("the caller disposes the device")]
    public async Task WhileTheModuleIsStillOff_ItIsSwitchedOnBefore(string what)
    {
        var board = new SdBoardDouble { Firmware = "3.10.0" };
        using var device = await board.ConnectInitializedDeviceAsync();
        device.WifiComesBackAfter = TimeSpan.FromHours(1);
        await device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound);
        Assert.False(board.WifiHasPower);

        switch (what)
        {
            case "a live stream starts":
                device.StartStreaming();
                break;
            case "the caller disconnects":
                await device.DisconnectAsync().WaitAsync(SdBoardDouble.Bound);
                break;
            default:
                await device.DisposeAsync().AsTask().WaitAsync(SdBoardDouble.Bound);
                break;
        }

        await board.Received(PowerOn);
        Assert.True(board.WifiHasPower);
        Assert.Equal(0, board.QueuedErrors);
    }

    /// <summary>A listing pauses a live stream and starts it again.</summary>
    [Fact]
    public async Task ListingDuringALiveStream_SwitchesTheModuleOnBeforeTheStreamGoesOn()
    {
        var board = new SdBoardDouble { Firmware = "3.10.0" };
        using var device = await board.ConnectInitializedDeviceAsync();
        device.WifiComesBackAfter = TimeSpan.FromHours(1);
        device.StartStreaming();

        await device.GetSdCardFilesAsync().WaitAsync(SdBoardDouble.Bound);

        await board.Received(PowerOn);
        await WaitUntil.ThatAsync(() => board.IsStreaming, "the stream to go on");
        Assert.True(board.WifiHasPower);
    }

    private static Task<SdCardRecording> StartAsync(SdBoardDevice device) =>
        device.StartSdCardLoggingAsync("own.bin").WaitAsync(SdBoardDouble.Bound);

    private static Task StopAsync(SdBoardDevice device) =>
        device.StopSdCardLoggingAsync().WaitAsync(SdBoardDouble.Bound);
}
