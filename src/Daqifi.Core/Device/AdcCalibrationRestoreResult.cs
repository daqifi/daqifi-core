namespace Daqifi.Core.Device;

/// <summary>
/// What <see cref="IAdcCalibrationBackup.RestoreAdcCalibrationAsync"/> did with each calibration.
/// </summary>
public sealed record AdcCalibrationRestoreResult
{
    /// <summary>Gets what it did with the factory calibration.</summary>
    public required AdcCalibrationRestoreOutcome Factory { get; init; }

    /// <summary>Gets what it did with the user calibration.</summary>
    public required AdcCalibrationRestoreOutcome User { get; init; }
}
