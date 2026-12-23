using System.Collections.Generic;
using Daqifi.Core.Channel;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Shared raw-value scaling for the SD-card log parsers, so the protobuf, CSV, and JSON
/// paths can never disagree about the same sample.
/// </summary>
internal static class SdCardAnalogScaling
{
    /// <summary>
    /// Converts one sample of a text log (CSV or JSON) to volts, with the conversion its unit
    /// needs. Only a raw ADC code goes through the calibration: the device has already applied
    /// it to volts and to millivolts, so a second pass would report a wrong voltage (issues #848
    /// and #1234).
    /// </summary>
    /// <param name="values">The sample's values, as the file states them.</param>
    /// <param name="unit">The unit the values are in.</param>
    /// <param name="config">The configuration to convert raw ADC codes with.</param>
    /// <param name="channelIndices">The channel number of each value, or <c>null</c>.</param>
    /// <returns>The values in volts, or raw ADC codes unchanged when there is no resolution to convert them with.</returns>
    internal static IReadOnlyList<double> ToVolts(
        IReadOnlyList<double> values,
        SdCardAnalogValueUnit unit,
        SdCardDeviceConfiguration? config,
        IReadOnlyList<int>? channelIndices) => unit switch
        {
            SdCardAnalogValueUnit.Volts => values,
            SdCardAnalogValueUnit.Millivolts => SdCardAnalogValueUnitRule.MillivoltsToVolts(values),
            _ => ScaleRawAnalogValues(values, config, channelIndices)
        };

    /// <summary>
    /// Scales raw ADC values to real voltage using device calibration data.
    /// Formula: <c>raw / resolution * portRange * calM * internalScaleM + calB</c>
    /// (see <see cref="AnalogScaling"/> — <c>calB</c> is an offset in volts and is
    /// deliberately not scaled by <c>internalScaleM</c>).
    /// </summary>
    /// <param name="rawValues">The per-channel raw ADC counts for one sample.</param>
    /// <param name="config">
    /// The device configuration supplying resolution, port range, calibration, and internal
    /// scale. When <c>null</c> or <see cref="SdCardDeviceConfiguration.FullScaleCount"/> is zero,
    /// <paramref name="rawValues"/> is returned unchanged.
    /// </param>
    /// <param name="channelIndices">
    /// The channel number each value belongs to, in the same order as
    /// <paramref name="rawValues"/>. A log that states which channels it holds — the CSV
    /// column header names them — passes them here, so that a value is scaled with its own
    /// channel's coefficients rather than with those of the channel at its position
    /// (closes #849). When <c>null</c>, or shorter than <paramref name="rawValues"/>, the
    /// remaining values fall back to their position, which is all a log that names no channels
    /// can offer.
    /// </param>
    /// <returns>The scaled values, in volts, or <paramref name="rawValues"/> as-is if no config is available.</returns>
    internal static IReadOnlyList<double> ScaleRawAnalogValues(
        IReadOnlyList<double> rawValues,
        SdCardDeviceConfiguration? config,
        IReadOnlyList<int>? channelIndices = null)
    {
        if (config == null || config.FullScaleCount == 0)
        {
            // No config or resolution available — return raw values as-is
            return rawValues;
        }

        var result = new double[rawValues.Count];
        for (var i = 0; i < rawValues.Count; i++)
        {
            var channel = channelIndices != null && i < channelIndices.Count
                ? channelIndices[i]
                : i;
            result[i] = ScaleChannel(rawValues[i], channel, config);
        }

        return result;
    }

    /// <summary>
    /// The channel number <see cref="ScaleRawAnalogValues(IReadOnlyList{double}, SdCardDeviceConfiguration?, IReadOnlyList{int}?)"/>
    /// uses for each of <paramref name="valueCount"/> values, exactly one per value, so an
    /// entry reports the same channels its values were scaled with.
    /// </summary>
    /// <param name="channelNumbers">The channel list the parse has, or <c>null</c> when it has none.</param>
    /// <param name="valueCount">How many analog values the entry holds.</param>
    /// <returns>
    /// <c>null</c> when <paramref name="channelNumbers"/> is <c>null</c> (every value taken by
    /// position); <paramref name="channelNumbers"/> itself when it has one number per value;
    /// otherwise a list of <paramref name="valueCount"/> numbers, taken from
    /// <paramref name="channelNumbers"/> where it reaches and from the position past its end —
    /// the same fallback the scaling applies.
    /// </returns>
    internal static IReadOnlyList<int>? EffectiveChannelNumbers(IReadOnlyList<int>? channelNumbers, int valueCount)
    {
        if (channelNumbers == null || channelNumbers.Count == valueCount)
        {
            return channelNumbers;
        }

        if (valueCount == 0)
        {
            return System.Array.Empty<int>();
        }

        var result = new int[valueCount];
        for (var i = 0; i < valueCount; i++)
        {
            result[i] = i < channelNumbers.Count ? channelNumbers[i] : i;
        }

        return result;
    }

    /// <summary>
    /// Scales raw ADC integer counts (the protobuf log format) to real voltage. Behaves
    /// identically to the <see cref="IReadOnlyList{Double}"/> overload, but reads each raw
    /// count directly instead of requiring the caller to pre-convert to <c>double</c>,
    /// avoiding an intermediate array when scaling is applied.
    /// </summary>
    /// <param name="rawValues">The per-channel raw ADC counts for one sample.</param>
    /// <param name="config">Same as the <see cref="IReadOnlyList{Double}"/> overload.</param>
    /// <param name="channelIndices">Same as the <see cref="IReadOnlyList{Double}"/> overload.</param>
    /// <returns>The scaled values, in volts, or <paramref name="rawValues"/> converted to <c>double</c> unscaled if no config is available.</returns>
    internal static IReadOnlyList<double> ScaleRawAnalogValues(
        IReadOnlyList<int> rawValues,
        SdCardDeviceConfiguration? config,
        IReadOnlyList<int>? channelIndices = null)
    {
        var result = new double[rawValues.Count];

        if (config == null || config.FullScaleCount == 0)
        {
            // No config or resolution available — copy the raw int counts through unscaled
            for (var ch = 0; ch < rawValues.Count; ch++)
            {
                result[ch] = rawValues[ch];
            }

            return result;
        }

        for (var i = 0; i < rawValues.Count; i++)
        {
            var channel = channelIndices != null && i < channelIndices.Count
                ? channelIndices[i]
                : i;
            result[i] = ScaleChannel(rawValues[i], channel, config);
        }

        return result;
    }

    /// <summary>
    /// Scales one raw count with channel <paramref name="channel"/>'s coefficients. A channel
    /// the configuration does not describe gets unity gain, no offset, a one-volt range, and a
    /// unity internal scale. That fallback never borrows another channel's coefficients, so it
    /// cannot report one channel's reading as another's.
    /// </summary>
    private static double ScaleChannel(double rawValue, int channel, SdCardDeviceConfiguration config)
    {
        var cal = config.CalibrationValues; // May be null — defaults applied per-channel below
        var portRange = config.PortRange;
        var intScale = config.InternalScaleM;

        var hasCal = cal != null && channel >= 0 && channel < cal.Count;
        var calM = hasCal ? cal![channel].Slope : 1.0;
        var calB = hasCal ? cal![channel].Offset : 0.0;
        var range = portRange != null && channel >= 0 && channel < portRange.Count ? portRange[channel] : 1.0;
        var scaleM = intScale != null && channel >= 0 && channel < intScale.Count ? intScale[channel] : 1.0;

        return AnalogScaling.Scale(rawValue, config.FullScaleCount, range, calM, scaleM, calB);
    }
}
