using System.Globalization;

namespace Daqifi.Core.Channel.Internal;

/// <summary>
/// The one rule for the name of a channel's pin (issue #1104): <c>AI5</c>, <c>DIO3</c>, <c>AO0</c>.
/// <see cref="IChannel.PhysicalName"/>, the status populator, and the export sources all take it
/// from here, so the name a channel gets on connect and the name an export writes cannot differ.
/// </summary>
internal static class ChannelNaming
{
    /// <summary>
    /// Gets the pin name of channel <paramref name="number"/> of type <paramref name="type"/>.
    /// </summary>
    /// <param name="type">The channel type.</param>
    /// <param name="number">The channel number.</param>
    /// <returns>The pin name, for example <c>AI5</c>.</returns>
    public static string PhysicalName(ChannelType type, int number)
    {
        var prefix = type switch
        {
            ChannelType.Analog => "AI",
            ChannelType.Digital => "DIO",
            ChannelType.AnalogOutput => "AO",
            _ => type.ToString(),
        };

        return prefix + number.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The name of a channel after the board stated <paramref name="boardName"/> for it. A name that is
    /// neither the default nor what the board stated before is somebody's choice, and stays.
    /// </summary>
    /// <param name="current">The name the channel has now.</param>
    /// <param name="defaultName">The name it has when nobody gave it one.</param>
    /// <param name="previousBoardName">What the board stated before, or <c>null</c>.</param>
    /// <param name="boardName">What the board states now, or <c>null</c>.</param>
    public static string AfterBoardName(
        string current, string defaultName, string? previousBoardName, string? boardName) =>
        current == (previousBoardName ?? defaultName) ? boardName ?? defaultName : current;
}
