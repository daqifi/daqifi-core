using System.Collections.Generic;

namespace Daqifi.Core.Device;

/// <summary>
/// The analog calibration a device had stored when <see cref="IAdcCalibrationBackup.ReadAdcCalibrationAsync"/>
/// read it. Holds plain values only, so it can be written to a file and read back.
/// </summary>
public sealed record AdcCalibrationBackup
{
    /// <summary>
    /// Gets the serial number of the device, as in <see cref="DeviceMetadata.SerialNumber"/>. A calibration
    /// is true for one device only, so it is not restored to another.
    /// </summary>
    public required string SerialNumber { get; init; }

    /// <summary>
    /// Gets the factory calibration, or <c>null</c> when the device has none.
    /// </summary>
    /// <remarks>
    /// Also <c>null</c> when each slope is 1 and each offset 0: firmware before v3.9.0 stored that by itself
    /// in a device that was never calibrated.
    /// </remarks>
    public IReadOnlyList<AdcChannelCalibration>? Factory { get; init; }

    /// <summary>Gets the user calibration, or <c>null</c> when none is stored.</summary>
    public IReadOnlyList<AdcChannelCalibration>? User { get; init; }

    /// <summary>Gets which of the two the device uses.</summary>
    public AdcCalibrationBank SelectedBank { get; init; }

    /// <summary>Gets whether there is anything that an erase could lose.</summary>
    public bool HasCalibration => Factory != null || User != null;
}
