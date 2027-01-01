using Daqifi.Core.Device;
using static Daqifi.Core.Tests.Device.CalibrationBackupAssist;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// <see cref="IAdcCalibrationBackup.RestoreAdcCalibrationAsync"/>: the calibration of a board survives an update that erases it.
/// </summary>
public class AdcCalibrationRestoreTests
{
    [Theory]
    [InlineData("3.7.2")]
    [InlineData("3.9.0")]
    [InlineData("3.10.0")]
    public async Task AnErasedCalibration_IsRestored(string firmware)
    {
        var factory = CalibrationBoardDouble.Calibration(0.01);
        var user = CalibrationBoardDouble.Calibration(0.02);
        var board = new CalibrationBoardDouble(firmware) { Factory = factory, User = user, Selected = 1 };
        using var device = await board.ConnectAsync();

        var backup = await ReadAsync(device);
        board.UpdateWithErase();
        var result = await RestoreAsync(device, backup);

        Assert.Equal(
            new AdcCalibrationRestoreResult { Factory = AdcCalibrationRestoreOutcome.Restored, User = AdcCalibrationRestoreOutcome.Restored }, result);
        AssertSame(factory, board.Factory);
        AssertSame(user, board.User);
        AssertSame(user, board.Live);
        Assert.Equal(1, board.Selected);
        Assert.Equal(3, board.Writes);
        await board.Board.Received("SYSTem:SYSInfoPB?");
    }

    [Fact]
    public async Task ACalibrationThatSurvived_IsNotWritten()
    {
        var board = new CalibrationBoardDouble { Factory = CalibrationBoardDouble.Calibration(0.01) };
        using var device = await board.ConnectAsync();

        var result = await RestoreAsync(device, await ReadAsync(device));

        Assert.Equal(AdcCalibrationRestoreOutcome.AlreadyPresent, result.Factory);
        Assert.Equal(0, board.Writes);
    }

    [Fact]
    public async Task AnotherCalibration_IsNotWrittenOver()
    {
        var board = new CalibrationBoardDouble { Factory = CalibrationBoardDouble.Calibration(0.01) };
        using var device = await board.ConnectAsync();
        var backup = await ReadAsync(device);

        var newer = CalibrationBoardDouble.Calibration(0.03);
        board.Factory = newer;
        var result = await RestoreAsync(device, backup);

        Assert.Equal(AdcCalibrationRestoreOutcome.KeptOther, result.Factory);
        AssertSame(newer, board.Factory);
        Assert.Equal(0, board.Writes);
    }

    /// <summary>The choice in the backup belongs to its own user calibration, and not to the one that is there now.</summary>
    [Fact]
    public async Task AnotherUserCalibration_IsNotChosen()
    {
        var factory = CalibrationBoardDouble.Calibration(0.01);
        var board = new CalibrationBoardDouble { Factory = factory, User = CalibrationBoardDouble.Calibration(0.02), Selected = 1 };
        using var device = await board.ConnectAsync();
        var backup = await ReadAsync(device);

        board.User = CalibrationBoardDouble.Calibration(0.03);
        board.Selected = 0;
        board.Boot();
        var result = await RestoreAsync(device, backup);

        Assert.Equal(AdcCalibrationRestoreOutcome.KeptOther, result.User);
        Assert.Equal(0, board.Selected);
        AssertSame(factory, board.Live);
        Assert.Equal(0, board.Writes);
    }

    [Fact]
    public async Task OnlyAUserCalibration_LeavesTheFactoryOneEmpty()
    {
        var user = CalibrationBoardDouble.Calibration(0.02);
        var board = new CalibrationBoardDouble { User = user };
        using var device = await board.ConnectAsync();

        var backup = await ReadAsync(device);
        board.UpdateWithErase();
        await RestoreAsync(device, backup);

        Assert.Null(board.Factory);
        AssertSame(user, board.User);

        // The board used the empty factory calibration before, and does so again.
        Assert.Equal(0, board.Selected);
        AssertSame(board.Uncalibrated(), board.Live);
    }
}
