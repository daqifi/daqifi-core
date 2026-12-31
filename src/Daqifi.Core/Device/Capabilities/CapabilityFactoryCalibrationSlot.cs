namespace Daqifi.Core.Device.Capabilities;

/// <summary>
/// What the factory calibration memory of a device holds, as reported in
/// <see cref="CapabilityCalibrationStatus.FactorySlot"/>.
/// </summary>
public enum CapabilityFactoryCalibrationSlot
{
    /// <summary>
    /// <c>"unknown"</c>: the device has not looked yet. A value this version of daqifi-core does not
    /// recognize also maps here.
    /// </summary>
    Unknown = 0,

    /// <summary><c>"blank"</c>: nothing is stored. Normal on a device that was never calibrated.</summary>
    Blank,

    /// <summary><c>"valid"</c>: a factory calibration is stored and can be read.</summary>
    Valid,

    /// <summary><c>"invalid"</c>: something is stored, but it failed the device's check, so it is damaged.</summary>
    Invalid
}
