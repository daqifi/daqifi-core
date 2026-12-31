namespace Daqifi.Core.Device;

/// <summary>
/// The calibration of one analog channel: volts = uncalibrated volts * slope + offset.
/// </summary>
public sealed record AdcChannelCalibration
{
    /// <summary>
    /// Gets the channel. Numbers from 248 are the device's internal monitoring channels, such as its supply
    /// voltages.
    /// </summary>
    public required int ChannelNumber { get; init; }

    /// <summary>Gets the slope (CalM). 1 when the channel is not calibrated.</summary>
    public required double Slope { get; init; }

    /// <summary>Gets the offset (CalB), in volts. 0 when the channel is not calibrated.</summary>
    public required double Offset { get; init; }
}
