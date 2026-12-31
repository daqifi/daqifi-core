namespace Daqifi.Core.Device;

/// <summary>
/// What a restore did with one of the two calibrations of a device.
/// </summary>
public enum AdcCalibrationRestoreOutcome
{
    /// <summary>The backup has none, so nothing was written.</summary>
    NotInBackup = 0,

    /// <summary>The device still had it, so nothing was written.</summary>
    AlreadyPresent,

    /// <summary>It was missing. It was written, and read back to check it.</summary>
    Restored,

    /// <summary>The device has another calibration than the backup. It was left as it is.</summary>
    KeptOther
}
