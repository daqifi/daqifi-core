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

    /// <summary>The missing factory calibration is written by then, and the board must not go on with it in place of the chosen one.</summary>
    [Fact]
    public async Task ARestoreWhoseLastLoadIsRefused_LeavesTheChosenCalibrationInUse()
    {
        var factory = CalibrationBoardDouble.Calibration(0.01);
        var board = new CalibrationBoardDouble { Factory = factory, User = CalibrationBoardDouble.Calibration(0.02), Selected = 1 };
        using var device = await board.ConnectAsync();
        var backup = await ReadAsync(device);
        board.Factory = null;

        // The restore reads the user calibration first, and puts it back after that.
        board.TakenBeforeARefusal["CONFigure:ADC:LOADcal"] = 2;
        await Assert.ThrowsAsync<DeviceCommandFailedException>(() => RestoreAsync(device, backup));

        AssertSame(factory, board.Factory);
        AssertSame(board.User, board.Live);
        Assert.Equal(1, board.Selected);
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

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task WithNoSerialNumber_NothingIsSavedOrRestored(string unknown)
    {
        var board = new CalibrationBoardDouble { Factory = CalibrationBoardDouble.Calibration(0.01) };
        using var device = await board.ConnectAsync();
        var backup = await ReadAsync(device) with { SerialNumber = unknown };
        device.UpdateMetadata(metadata => metadata with { SerialNumber = unknown });

        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(device));
        board.UpdateWithErase();
        await Assert.ThrowsAsync<ArgumentException>(() => RestoreAsync(device, backup));
        Assert.Equal(0, board.Writes);
    }

    /// <summary>A gap in one bank stops the other one too, so that the device is not left with a part.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABackupWithoutAChannelOfTheBoard_IsRefusedBeforeTheFirstWrite(bool gapInUserBank)
    {
        var board = new CalibrationBoardDouble
        {
            Factory = CalibrationBoardDouble.Calibration(0.01),
            User = CalibrationBoardDouble.Calibration(0.02),
        };
        using var device = await board.ConnectAsync();
        var complete = await ReadAsync(device);
        var backup = gapInUserBank
            ? complete with { User = [.. complete.User!.Where(value => value.ChannelNumber != 1)] }
            : complete with { Factory = [.. complete.Factory!.Where(value => value.ChannelNumber != 1)] };
        board.UpdateWithErase();

        await Assert.ThrowsAsync<ArgumentException>(() => RestoreAsync(device, backup));
        Assert.Equal(0, board.Writes);
        AssertSame(board.Uncalibrated(), board.Live);

        var result = await RestoreAsync(device, complete);
        Assert.Equal(AdcCalibrationRestoreOutcome.Restored, result.Factory);
        Assert.Equal(AdcCalibrationRestoreOutcome.Restored, result.User);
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
