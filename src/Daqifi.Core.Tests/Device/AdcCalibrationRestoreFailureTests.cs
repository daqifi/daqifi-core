using Daqifi.Core.Device;
using static Daqifi.Core.Tests.Device.CalibrationBackupAssist;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// <see cref="IAdcCalibrationBackup.RestoreAdcCalibrationAsync"/>: a restore that cannot be done, or that went wrong, does no harm.
/// </summary>
public class AdcCalibrationRestoreFailureTests
{
    [Fact]
    public async Task ARefusedSave_IsAFailure_AndCanBeRepeated()
    {
        var factory = CalibrationBoardDouble.Calibration(0.01);
        var board = new CalibrationBoardDouble { Factory = factory };
        using var device = await board.ConnectAsync();
        var backup = await ReadAsync(device);
        board.UpdateWithErase();

        board.Refusals["CONFigure:ADC:SAVEFcal"] = CalibrationBoardDouble.ExecutionError;
        await Assert.ThrowsAsync<DeviceCommandFailedException>(() => RestoreAsync(device, backup));
        AssertSame(board.Uncalibrated(), board.Live);

        board.Refusals.Clear();
        await RestoreAsync(device, backup);
        AssertSame(factory, board.Factory);
        AssertSame(factory, board.Live);
    }

    [Fact]
    public async Task ASaveThatStoredSomethingElse_IsAFailure()
    {
        var board = new CalibrationBoardDouble { Factory = CalibrationBoardDouble.Calibration(0.01) };
        using var device = await board.ConnectAsync();
        var backup = await ReadAsync(device);
        board.UpdateWithErase();
        board.SavesWrongValues = true;

        await Assert.ThrowsAsync<DeviceCommandFailedException>(() => RestoreAsync(device, backup));
    }

    [Fact]
    public async Task ABackupOfAnotherBoard_IsRefused()
    {
        var board = new CalibrationBoardDouble { Factory = CalibrationBoardDouble.Calibration(0.01) };
        using var device = await board.ConnectAsync();
        var backup = await ReadAsync(device) with { SerialNumber = "5678" };
        board.UpdateWithErase();

        await Assert.ThrowsAsync<ArgumentException>(() => RestoreAsync(device, backup));
        Assert.Equal(0, board.Writes);
    }

    public static TheoryData<AdcChannelCalibration[]> UnusableBanks => new()
    {
        Array.Empty<AdcChannelCalibration>(),
        new[] { Channel(0, double.NaN, 0) },
        new[] { Channel(0, 1.1, 0), Channel(0, 1.2, 0) },
    };

    [Theory]
    [MemberData(nameof(UnusableBanks))]
    public async Task ABackupThatIsNotUsable_IsRefused(AdcChannelCalibration[] bank)
    {
        var board = new CalibrationBoardDouble();
        using var device = await board.ConnectAsync();
        var backup = new AdcCalibrationBackup { SerialNumber = "1234", Factory = bank };

        await Assert.ThrowsAsync<ArgumentException>(() => RestoreAsync(device, backup));
        Assert.Equal(0, board.Writes);
    }

    private static AdcChannelCalibration Channel(int number, double slope, double offset) =>
        new() { ChannelNumber = number, Slope = slope, Offset = offset };
}
