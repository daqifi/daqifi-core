namespace Daqifi.Core.Device.Capabilities;

/// <summary>
/// A sensor that is built into the board behind an analog input, as the capability document states it
/// in <c>channels[].sensor</c> (ADR 0004).
/// </summary>
/// <remarks>
/// The input itself still measures volts, and its <c>unit</c>, its range and its calibration are about
/// those volts, so a program that does not know this object shows a correct voltage. The sensor's
/// reading is <c>volts * <see cref="Slope"/> + <see cref="Intercept"/></c>.
/// </remarks>
public sealed class CapabilitySensor
{
    /// <summary>Gets what the sensor measures, e.g. <c>"pressure"</c>, or <c>null</c> when not stated.</summary>
    public string? Quantity { get; init; }

    /// <summary>Gets the unit of the sensor's reading, e.g. <c>"psi"</c>.</summary>
    public required string Unit { get; init; }

    /// <summary>Gets how much the reading changes per volt. Finite, and never 0.</summary>
    public required double Slope { get; init; }

    /// <summary>Gets the reading at 0 V.</summary>
    public double Intercept { get; init; }
}
