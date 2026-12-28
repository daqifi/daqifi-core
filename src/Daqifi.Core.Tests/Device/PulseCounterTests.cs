using Daqifi.Core.Channel;
using Daqifi.Core.Device;
using Daqifi.Core.Firmware;
using Daqifi.Core.Tests.Device.SdCard;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// The pulse counters of <see cref="IPulseMeasurement"/>.
/// </summary>
public class PulseCounterTests
{
    [Fact]
    public async Task ACounter_CountsUntilItIsStopped()
    {
        var board = new PulseBoardDouble();
        using var device = await board.ConnectAsync();
        var pin = PulseBoardDouble.Pin(device, 3);

        await device.StartPulseCounterAsync(pin).WaitAsync(SdBoardDouble.Bound);
        Assert.Equal(0, await device.GetPulseCountAsync(pin).WaitAsync(SdBoardDouble.Bound));

        // The board counts in 48 bits.
        board.Counts[3] = 281_474_976_710_655;
        Assert.Equal(281_474_976_710_655, await device.GetPulseCountAsync(pin).WaitAsync(SdBoardDouble.Bound));

        await device.ResetPulseCountAsync(pin).WaitAsync(SdBoardDouble.Bound);
        Assert.Equal(0, await device.GetPulseCountAsync(pin).WaitAsync(SdBoardDouble.Bound));

        await device.StopPulseCounterAsync(pin).WaitAsync(SdBoardDouble.Bound);
        Assert.Null(await device.GetPulseCountAsync(pin).WaitAsync(SdBoardDouble.Bound));
    }

    [Fact]
    public async Task StartingACounterThatRuns_KeepsItsCount()
    {
        var board = new PulseBoardDouble { Counts = { [11] = 42 } };
        using var device = await board.ConnectAsync();

        await device.StartPulseCounterAsync(PulseBoardDouble.Pin(device, 11)).WaitAsync(SdBoardDouble.Bound);

        Assert.Equal(42, await device.GetPulseCountAsync(PulseBoardDouble.Pin(device, 11)).WaitAsync(SdBoardDouble.Bound));
    }

    [Theory]
    [InlineData(5)] // cannot count
    [InlineData(12)] // shares its counter with 3
    public async Task ACounterThatTheBoardRefuses_IsReportedWithTheLikelyReasons(int number)
    {
        var board = new PulseBoardDouble { Counts = { [3] = 0 } };
        using var device = await board.ConnectAsync();

        var refused = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => device.StartPulseCounterAsync(PulseBoardDouble.Pin(device, number)).WaitAsync(SdBoardDouble.Bound));

        Assert.Equal(-200, refused.ErrorCode);
        Assert.Equal($"DIO:COUNter:ENAble {number},1", refused.Command);
        Assert.Contains("DIO 0, 3, 11 and 12", refused.Message, StringComparison.Ordinal);
        Assert.Contains("other terminal of the pair", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResettingATerminalWithoutACounter_IsRefused()
    {
        var board = new PulseBoardDouble();
        using var device = await board.ConnectAsync();

        var refused = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => device.ResetPulseCountAsync(PulseBoardDouble.Pin(device, 3)).WaitAsync(SdBoardDouble.Bound));

        Assert.Contains("no counter runs", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOlderError_IsNotTakenForARefusal()
    {
        var board = new PulseBoardDouble();
        using var device = await board.ConnectAsync();
        board.Errors.Enqueue("-222,\"Data out of range\"");

        await device.StartPulseCounterAsync(PulseBoardDouble.Pin(device, 3)).WaitAsync(SdBoardDouble.Bound);

        Assert.Equal(0, board.Counts[3]);
    }

    [Fact]
    public async Task ACountWithAnOlderReplyInFront_IsAskedAgain()
    {
        var board = new PulseBoardDouble { Counts = { [3] = 7 } };
        using var device = await board.ConnectAsync();
        board.LateReply = "1";

        Assert.Equal(7, await device.GetPulseCountAsync(PulseBoardDouble.Pin(device, 3)).WaitAsync(SdBoardDouble.Bound));

        Assert.Equal(2, board.Board.Commands.Count(command => command == "DIO:COUNter? 3"));
    }

    [Fact]
    public async Task DuringAStream_NothingIsSent()
    {
        var board = new PulseBoardDouble { Counts = { [3] = 5 } };
        using var device = await board.ConnectAsync();
        var pin = PulseBoardDouble.Pin(device, 3);
        device.StartStreaming();
        await board.Board.Received("SYSTem:StartStreamData");

        await Assert.ThrowsAsync<InvalidOperationException>(() => device.GetPulseCountAsync(pin));
        await Assert.ThrowsAsync<InvalidOperationException>(() => device.StopPulseCounterAsync(pin));
        await Assert.ThrowsAsync<InvalidOperationException>(() => device.MeasureDutyCyclePercentAsync(pin));
        Assert.DoesNotContain(board.Board.Commands, PulseBoardDouble.IsAboutPulses);

        device.StopStreaming();
        Assert.Equal(5, await device.GetPulseCountAsync(pin).WaitAsync(SdBoardDouble.Bound));
    }

    [Fact]
    public async Task OlderFirmware_IsRefusedAndNotAsked()
    {
        var board = new PulseBoardDouble("3.7.2");
        using var device = await board.ConnectAsync();

        var refused = await Assert.ThrowsAsync<FeatureNotSupportedException>(
            () => device.StartPulseCounterAsync(PulseBoardDouble.Pin(device, 3)));

        Assert.Equal(DeviceFeature.PulseMeasurement, refused.Feature);
        Assert.Equal(new FirmwareVersion(3, 8, 0, 0, null, 0), refused.RequiredVersion);
        Assert.DoesNotContain(board.Board.Commands, PulseBoardDouble.IsAboutPulses);
    }

    [Fact]
    public async Task AChannelOfAnotherDevice_IsRefused()
    {
        using var device = await new PulseBoardDouble().ConnectAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => device.GetPulseCountAsync(new DigitalChannel(3)));
        await Assert.ThrowsAsync<ArgumentNullException>(() => device.GetPulseCountAsync(null!));
    }
}
