using Daqifi.Core.Device;
using Daqifi.Core.Tests.Device.SdCard;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// The frequency, period, pulse width and duty cycle of <see cref="IPulseMeasurement"/>.
/// </summary>
public class PulseMeasurementTests
{
    [Fact]
    public async Task TheMeasurements_AreReadAsTheBoardWritesThem()
    {
        var board = new PulseBoardDouble
        {
            Signals =
            {
                ["DIO:MEASure:FREQuency? 4"] = "999.988095379901",
                ["DIO:MEASure:FREQuency? 4,7000"] = "0.3",
                ["DIO:MEASure:PERiod? 4"] = "1000.0119047619",
                ["DIO:MEASure:PWIDth? 4,1"] = "250",
                ["DIO:MEASure:PWIDth? 4,0"] = "7.5e+02",
                ["DIO:MEASure:DUTY? 4"] = "25",
            },
        };
        using var device = await board.ConnectAsync();
        var pin = PulseBoardDouble.Pin(device, 4);

        Assert.Equal(999.988095379901, await device.MeasureFrequencyHzAsync(pin).WaitAsync(SdBoardDouble.Bound));
        Assert.Equal(0.3, await device.MeasureFrequencyHzAsync(pin, TimeSpan.FromSeconds(7)).WaitAsync(SdBoardDouble.Bound));
        Assert.Equal(1000.0119047619, await device.MeasurePeriodMicrosecondsAsync(pin).WaitAsync(SdBoardDouble.Bound));
        Assert.Equal(250, await device.MeasurePulseWidthMicrosecondsAsync(pin).WaitAsync(SdBoardDouble.Bound));
        Assert.Equal(750, await device.MeasurePulseWidthMicrosecondsAsync(pin, high: false).WaitAsync(SdBoardDouble.Bound));
        Assert.Equal(25, await device.MeasureDutyCyclePercentAsync(pin).WaitAsync(SdBoardDouble.Bound));
    }

    [Fact]
    public async Task ATerminalWithoutASignal_IsReportedAsSuch()
    {
        var board = new PulseBoardDouble();
        using var device = await board.ConnectAsync();

        var refused = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => device.MeasureFrequencyHzAsync(PulseBoardDouble.Pin(device, 4)).WaitAsync(SdBoardDouble.Bound));

        Assert.Equal(-200, refused.ErrorCode);
        Assert.Contains("there is no signal", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMeasurementOfASlowSignal_IsWaitedFor()
    {
        // Longer than any other command of this kind is given.
        var board = new PulseBoardDouble { Signals = { ["DIO:MEASure:PERiod? 4"] = "2000000" } };
        using var device = await board.ConnectAsync();
        board.Measuring = () => Thread.Sleep(TimeSpan.FromSeconds(3.5));

        Assert.Equal(2_000_000, await device.MeasurePeriodMicrosecondsAsync(PulseBoardDouble.Pin(device, 4)).WaitAsync(SdBoardDouble.Bound));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancelledMeasurement_IsWaitedOut_SoItsAnswerIsNotTakenForTheNextOne(bool hasSignal)
    {
        var board = new PulseBoardDouble
        {
            Signals = { ["DIO:MEASure:FREQuency? 5"] = "50" },
        };
        if (hasSignal)
        {
            board.Signals["DIO:MEASure:FREQuency? 4"] = "1000";
        }

        using var device = await board.ConnectAsync();
        using var measuring = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        board.Measuring = () =>
        {
            measuring.Set();
            release.Wait(SdBoardDouble.Bound);
        };
        using var cancel = new CancellationTokenSource();

        var cancelled = device.MeasureFrequencyHzAsync(PulseBoardDouble.Pin(device, 4), cancellationToken: cancel.Token);
        Assert.True(measuring.Wait(SdBoardDouble.Bound));
        await cancel.CancelAsync();
        var next = device.MeasureFrequencyHzAsync(PulseBoardDouble.Pin(device, 5));
        Assert.False(cancelled.IsCompleted);
        release.Set();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(SdBoardDouble.Bound));
        Assert.Equal(50, await next.WaitAsync(SdBoardDouble.Bound));
    }

    [Fact]
    public async Task ABoardThatDoesNotKnowTheCommands_IsReportedAsNotSupported()
    {
        var board = new PulseBoardDouble { KnowsTheCommands = false };
        using var device = await board.ConnectAsync();

        await Assert.ThrowsAsync<FeatureNotSupportedException>(
            () => device.GetPulseCountAsync(PulseBoardDouble.Pin(device, 3)).WaitAsync(SdBoardDouble.Bound));
        await Assert.ThrowsAsync<FeatureNotSupportedException>(
            () => device.MeasureFrequencyHzAsync(PulseBoardDouble.Pin(device, 3)).WaitAsync(SdBoardDouble.Bound));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(60_001)]
    public async Task AGateThatTheBoardWouldChange_IsRefused(int milliseconds)
    {
        using var device = await new PulseBoardDouble().ConnectAsync();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => device.MeasureFrequencyHzAsync(PulseBoardDouble.Pin(device, 3), TimeSpan.FromMilliseconds(milliseconds)));
    }

    [Fact]
    public async Task WithoutAConnection_EachCallIsRefused()
    {
        using var device = await new PulseBoardDouble().ConnectAsync();
        var pin = PulseBoardDouble.Pin(device, 3);
        device.Disconnect();

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => device.GetPulseCountAsync(pin));
        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => device.MeasureFrequencyHzAsync(pin));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADisconnectOrADrop_EndsAMeasurementAtOnce(bool disconnects)
    {
        var board = new PulseBoardDouble { MeasuresForever = true };
        using var device = await board.ConnectAsync();
        var measuring = device.MeasureFrequencyHzAsync(PulseBoardDouble.Pin(device, 4), TimeSpan.FromSeconds(60));
        await board.Board.Received("DIO:MEASure:FREQuency? 4,60000");

        if (disconnects)
        {
            await device.DisconnectAsync().WaitAsync(SdBoardDouble.Bound);
        }
        else
        {
            board.Board.Drop();
        }

        // The board could take 270 seconds.
        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => measuring.WaitAsync(SdBoardDouble.Bound));
    }
}
