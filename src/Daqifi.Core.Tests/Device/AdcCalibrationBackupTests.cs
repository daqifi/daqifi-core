using System.Text.Json;
using Daqifi.Core.Communication;
using Daqifi.Core.Device;
using static Daqifi.Core.Tests.Device.CalibrationBackupAssist;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// <see cref="IAdcCalibrationBackup.ReadAdcCalibrationAsync"/>: all that a board has stored, read without a change.
/// </summary>
public class AdcCalibrationBackupTests
{
    [Fact]
    public async Task ReadingTheCalibration_WritesNothingAndChangesNothing()
    {
        var board = new CalibrationBoardDouble
        {
            Factory = CalibrationBoardDouble.Calibration(0.01),
            User = CalibrationBoardDouble.Calibration(0.02),
        };
        using var device = await board.ConnectAsync();

        // A program can change a live value without a save.
        board.Live[1] = (1.5, 0.25);
        var live = new Dictionary<int, (double, double)>(board.Live);

        var backup = await ReadAsync(device);

        AssertSame(board.Factory, backup.Factory!.ToDictionary(value => value.ChannelNumber, value => (value.Slope, value.Offset)));
        AssertSame(board.User, backup.User!.ToDictionary(value => value.ChannelNumber, value => (value.Slope, value.Offset)));
        Assert.Equal(AdcCalibrationBank.Factory, backup.SelectedBank);
        Assert.Equal("1234", backup.SerialNumber);
        Assert.Equal(live, board.Live);
        Assert.Equal(0, board.Writes);
    }

    [Theory]
    [InlineData("3.7.2")]
    [InlineData("3.9.0")]
    [InlineData("3.10.0")]
    public async Task ABoardThatWasNeverCalibrated_HasNothingToSaveOrRestore(string firmware)
    {
        var board = new CalibrationBoardDouble(firmware);
        using var device = await board.ConnectAsync();

        var backup = await ReadAsync(device);
        var result = await RestoreAsync(device, backup);

        Assert.False(backup.HasCalibration);
        Assert.Equal(
            new AdcCalibrationRestoreResult { Factory = AdcCalibrationRestoreOutcome.NotInBackup, User = AdcCalibrationRestoreOutcome.NotInBackup }, result);
        Assert.DoesNotContain("CONFigure:ADC:SAVEFcal", board.Board.Commands);
        Assert.Equal(0, board.Writes);
    }

    /// <summary>Firmware 3.9.0 refuses a load with the same code when a bank is empty and when another program streams.</summary>
    [Theory]
    [InlineData("3.9.0", CalibrationBoardDouble.ExecutionError)]
    [InlineData("3.10.0", CalibrationBoardDouble.SettingsConflict)]
    public async Task ABoardThatRefusesBecauseItStreams_IsNotTakenForUncalibrated(string firmware, string error)
    {
        var board = new CalibrationBoardDouble(firmware) { Factory = CalibrationBoardDouble.Calibration(0.01) };
        using var device = await board.ConnectAsync();
        board.RefusesChangesWith = error;

        await Assert.ThrowsAsync<DeviceCommandFailedException>(() => ReadAsync(device));
    }

    [Fact]
    public async Task AFactoryCalibrationThatDoesNotLoad_IsAFailure()
    {
        var board = new CalibrationBoardDouble { FactorySlot = "valid" };
        using var device = await board.ConnectAsync();

        await Assert.ThrowsAsync<DeviceCommandFailedException>(() => ReadAsync(device));
    }

    /// <summary>The live values are read first, and then the factory ones: two answers for each of the ten channels.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(23)]
    public async Task ALostAnswer_IsAskedForAgain(int answersBefore)
    {
        var board = new CalibrationBoardDouble { Factory = CalibrationBoardDouble.Calibration(0.01) };
        using var device = await board.ConnectAsync();
        board.LostAnswers = 1;
        board.AnswersBeforeTheLoss = answersBefore;

        var backup = await ReadAsync(device);

        Assert.Equal(0, board.LostAnswers);
        AssertSame(board.Factory, backup.Factory!.ToDictionary(value => value.ChannelNumber, value => (value.Slope, value.Offset)));
        AssertSame(board.Factory, board.Live);
    }

    /// <summary>The factory values are loaded by then. The board must not go on with them in place of its own.</summary>
    [Fact]
    public async Task AReadThatFailsHalfway_LeavesTheLiveValuesAsTheyWere()
    {
        var board = new CalibrationBoardDouble
        {
            Factory = CalibrationBoardDouble.Calibration(0.01),
            User = CalibrationBoardDouble.Calibration(0.02),
            Selected = 1,
        };
        using var device = await board.ConnectAsync();
        board.Refusals["CONFigure:ADC:LOADcal"] = CalibrationBoardDouble.SettingsConflict;

        await Assert.ThrowsAsync<DeviceCommandFailedException>(() => ReadAsync(device));

        AssertSame(board.User, board.Live);
        Assert.Equal(0, board.Writes);
    }

    /// <summary>Both calibrations are read by then, and only the way back is refused.</summary>
    [Fact]
    public async Task AReadWhoseLastLoadIsRefused_LeavesTheLiveValuesAsTheyWere()
    {
        var board = new CalibrationBoardDouble
        {
            Factory = CalibrationBoardDouble.Calibration(0.01),
            User = CalibrationBoardDouble.Calibration(0.02),
        };
        using var device = await board.ConnectAsync();
        board.Live[1] = (1.5, 0.25);
        var live = new Dictionary<int, (double, double)>(board.Live);
        board.TakenBeforeARefusal["CONFigure:ADC:LOADFcal"] = 1;

        await Assert.ThrowsAsync<DeviceCommandFailedException>(() => ReadAsync(device));

        AssertSame(live, board.Live);
        Assert.Equal(0, board.Writes);
    }

    [Fact]
    public async Task AStoredValueThatIsNoNumber_IsAFailure()
    {
        var factory = CalibrationBoardDouble.Calibration(0.01);
        factory[1] = (9.9e37, 0);
        var board = new CalibrationBoardDouble { Factory = factory };
        using var device = await board.ConnectAsync();

        await Assert.ThrowsAsync<DeviceCommandFailedException>(() => ReadAsync(device));
    }

    [Fact]
    public async Task DuringAStream_NothingIsSent()
    {
        var board = new CalibrationBoardDouble();
        using var device = await board.ConnectAsync();
        device.StartStreaming();

        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(device));
        Assert.DoesNotContain(board.Board.Commands, command => command.StartsWith("CONFigure:ADC:", StringComparison.Ordinal));
    }

    /// <summary>The stream of a second program, seen from the USB link, and a recording that it started.</summary>
    [Theory]
    [InlineData(StreamInterface.Wifi)]
    [InlineData(StreamInterface.SdCard)]
    public async Task WhileAnotherProgramHasTheBoard_TheCallsSaySoAndChangeNothing(StreamInterface destination)
    {
        var board = new CalibrationBoardDouble { Factory = CalibrationBoardDouble.Calibration(0.01) };
        using var device = await board.ConnectAsync();
        var backup = await ReadAsync(device);
        board.Board.Interface = destination;
        board.Board.IsStreaming = true;
        var sent = board.Board.Commands.Count;

        var refusal = await Assert.ThrowsAsync<DeviceInUseByOtherClientException>(() => ReadAsync(device));
        await Assert.ThrowsAsync<DeviceInUseByOtherClientException>(() => RestoreAsync(device, backup));

        Assert.Contains("calibration", refusal.Message, StringComparison.Ordinal);
        Assert.True(board.Board.IsStreaming);
        Assert.DoesNotContain(board.Board.Commands.Skip(sent), command => command.StartsWith("CONFigure:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhenTheBoardDoesNotSayWhetherItStreams_ThereIsNoBackup()
    {
        var board = new CalibrationBoardDouble { Factory = CalibrationBoardDouble.Calibration(0.01) };
        using var device = await board.ConnectAsync();
        board.Board.StreamingStateAnswers = 0;
        var sent = board.Board.Commands.Count;

        await Assert.ThrowsAsync<DeviceCommandFailedException>(() => ReadAsync(device));
        Assert.DoesNotContain(board.Board.Commands.Skip(sent), command => command.StartsWith("CONFigure:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhileTheBoardSendsRawCodes_ThereIsNoBackup()
    {
        var board = new CalibrationBoardDouble { Selected = 2 };
        using var device = await board.ConnectAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(device));
    }

    [Fact]
    public async Task ABackup_SurvivesAFile()
    {
        var board = new CalibrationBoardDouble { Factory = CalibrationBoardDouble.Calibration(0.01), Selected = 0 };
        using var device = await board.ConnectAsync();
        var backup = await ReadAsync(device);

        var read = JsonSerializer.Deserialize<AdcCalibrationBackup>(JsonSerializer.Serialize(backup))!;

        Assert.Equal(backup.SerialNumber, read.SerialNumber);
        Assert.Equal(backup.SelectedBank, read.SelectedBank);
        Assert.Equal(backup.Factory, read.Factory);
        Assert.Null(read.User);
    }
}
