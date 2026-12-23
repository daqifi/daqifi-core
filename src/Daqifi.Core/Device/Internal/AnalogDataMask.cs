using System.Numerics;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// Reads <c>analog_in_data_mask</c>, which says which channels a short analog frame holds.
/// </summary>
/// <remarks>
/// Bit <c>j</c> set means the <c>j</c>-th <em>enabled</em> channel, in ascending channel order, has
/// a value in the frame. It is not channel <c>j</c>. Firmware sends it from 3.10.0, and only on a
/// frame with fewer values than enabled channels (daqifi-nyquist-firmware #62), so zero means the
/// frame carries no mask.
/// </remarks>
internal static class AnalogDataMask
{
    /// <summary>
    /// Whether a mask can describe a frame: it names one channel per value, and none past the
    /// last enabled channel. A mask that cannot says nothing about which channel a value is.
    /// </summary>
    /// <param name="mask">The frame's mask.</param>
    /// <param name="valueCount">How many analog values the frame holds.</param>
    /// <param name="enabledChannelCount">How many channels are enabled, or <c>null</c> when that is not known.</param>
    internal static bool Fits(uint mask, int valueCount, int? enabledChannelCount) =>
        BitOperations.PopCount(mask) == valueCount
        && (enabledChannelCount is not { } enabled || HighestPosition(mask) < enabled);

    /// <summary>
    /// The position of the last channel a non-zero mask names, among the enabled channels.
    /// </summary>
    internal static int HighestPosition(uint mask) => BitOperations.Log2(mask);

    /// <summary>
    /// Takes the next channel off a non-zero mask, in the order the values are in, and returns its
    /// position among the enabled channels.
    /// </summary>
    internal static int TakeNextPosition(ref uint mask)
    {
        var position = BitOperations.TrailingZeroCount(mask);
        mask &= mask - 1;
        return position;
    }
}
