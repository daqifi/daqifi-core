using Daqifi.Core.Channel;
using Daqifi.Core.Channel.Internal;

namespace Daqifi.Core.Device.Capabilities;

/// <summary>
/// Gives each channel what the capability document says about it: its name, and for an analog input
/// the unit of its readings or the sensor that is built in behind it (#501, ADR 0004).
/// </summary>
/// <remarks>
/// <para>
/// A plain unit arrives as an <em>identity</em> <see cref="ChannelScaling"/>, a label with no
/// arithmetic, because that is exactly what the device is stating: these readings are volts. A
/// built-in sensor arrives as a conversion from those volts.
/// </para>
/// <para>
/// A name or a scaling that the caller chose is never replaced. This runs again on every capability
/// refresh (the MCP layer re-reads the document after each channel-configuration call), so replacing
/// it here would quietly undo a transducer conversion minutes after it was set. What an earlier
/// document gave the channel is replaced, and taken back when there is no document any more: it
/// described another board.
/// </para>
/// </remarks>
internal static class CapabilityChannelDescriptions
{
    /// <summary>
    /// Applies what the document says about each of <paramref name="channels"/>.
    /// </summary>
    /// <param name="channels">The device's channels.</param>
    /// <param name="document">The parsed capability document, or <c>null</c> when there is none.</param>
    /// <returns>How many analog inputs were given a scaling, for logging.</returns>
    internal static int Apply(IEnumerable<IChannel>? channels, CapabilityDocument? document)
    {
        var scalingsApplied = 0;
        foreach (var channel in channels ?? [])
        {
            var description = document?.FindChannel(channel.Type, channel.ChannelNumber);

            if (channel is IBoardNamedChannel named)
            {
                named.ApplyBoardName(description?.Name);
            }

            if (channel is AnalogChannel analog && analog.ApplyBoardScaling(ScalingOf(description)))
            {
                scalingsApplied++;
            }
        }

        return scalingsApplied;
    }

    private static ChannelScaling? ScalingOf(CapabilityChannel? description)
    {
        if (description?.Sensor is { } sensor)
        {
            return new ChannelScaling(sensor.Slope, sensor.Intercept, sensor.Unit);
        }

        return string.IsNullOrWhiteSpace(description?.Unit)
            ? null
            : ChannelScaling.Identity.WithUnit(description.Unit);
    }
}
