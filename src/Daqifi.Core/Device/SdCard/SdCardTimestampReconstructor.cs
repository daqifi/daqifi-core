using System;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Reconstructs absolute sample timestamps from a device's raw tick counter.
/// </summary>
/// <param name="timestampFrequencyHz">
/// Device ticks per second, or zero when the log and fallback supply no frequency.
/// </param>
internal sealed class SdCardTimestampReconstructor(uint timestampFrequencyHz)
{
    private uint? _previousTimestamp;
    private Int128 _elapsedDeviceTicks;

    /// <summary>Creates a clock for a CSV, JSON or binary log at its resolved frequency.</summary>
    public static SdCardTimestampReconstructor ForTimestampFrequency(uint timestampFrequencyHz) =>
        new(timestampFrequencyHz);

    /// <summary>Whether the parser can timestamp samples from the device counter.</summary>
    public bool HasDeviceClock => timestampFrequencyHz != 0;

    /// <summary>
    /// Advances the reconstruction by one sample and returns its absolute timestamp.
    /// </summary>
    /// <param name="rawTimestamp">The sample's raw device tick count.</param>
    /// <param name="baseTime">The absolute time the session anchors its first sample to.</param>
    /// <param name="mayStepBack">
    /// <c>true</c> when this sample can be earlier than the one before it, because the two were
    /// stamped by different sources. A lower tick count is then a step back when that is the
    /// shorter way round the counter, and not a wraparound.
    /// </param>
    /// <returns>
    /// <paramref name="baseTime"/> for the first sample or an unknown clock. Otherwise,
    /// <paramref name="baseTime"/> plus the elapsed device-clock time accumulated since,
    /// computed via <see cref="SdCardTickDelta.Compute"/> so a wraparound of the 32-bit tick
    /// counter is treated as elapsed time rather than time moving backwards.
    /// </returns>
    public DateTime Advance(uint rawTimestamp, DateTime baseTime, bool mayStepBack = false)
    {
        if (!HasDeviceClock || _previousTimestamp == null)
        {
            _previousTimestamp = rawTimestamp;
            return baseTime;
        }

        _elapsedDeviceTicks += mayStepBack
            ? unchecked((int)(rawTimestamp - _previousTimestamp.Value))
            : SdCardTickDelta.Compute(_previousTimestamp.Value, rawTimestamp);
        _previousTimestamp = rawTimestamp;

        // Scale the cumulative count so fractions of a DateTime tick carry into later
        // samples. At 42 MHz the product outgrows 64 bits in less than a day (#1192).
        var elapsedTicks = _elapsedDeviceTicks * TimeSpan.TicksPerSecond / timestampFrequencyHz;
        return baseTime.AddTicks(checked((long)elapsedTicks));
    }
}
