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

    /// <summary>The ticks from each of the last two samples to the one before it, the newest first.</summary>
    private (long Last, long Before)? _forwardSteps;

    /// <summary>Creates a clock for a CSV, JSON or binary log at its resolved frequency.</summary>
    public static SdCardTimestampReconstructor ForTimestampFrequency(uint timestampFrequencyHz) =>
        new(timestampFrequencyHz);

    private const long CounterTurn = 1L << 32;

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
    /// <remarks>
    /// A damaged tick count costs its own sample the right time and no other. The way out to a wrong
    /// count and back is one whole turn of the counter too long (102 s at 42 MHz), and that turn is
    /// taken off again. So the sample after the damaged one can be earlier than it.
    /// </remarks>
    public DateTime Advance(uint rawTimestamp, DateTime baseTime, bool mayStepBack = false)
    {
        if (!HasDeviceClock || _previousTimestamp == null)
        {
            _previousTimestamp = rawTimestamp;
            return baseTime;
        }

        if (mayStepBack)
        {
            _elapsedDeviceTicks += unchecked((int)(rawTimestamp - _previousTimestamp.Value));
            _forwardSteps = null;
        }
        else
        {
            var step = SdCardTickDelta.Compute(_previousTimestamp.Value, rawTimestamp);
            _elapsedDeviceTicks += step;
            if (_forwardSteps is { } steps && PreviousCountWasWrong(step, steps.Last, steps.Before))
            {
                _elapsedDeviceTicks -= CounterTurn;
                // The two steps by way of the wrong count say nothing about the rate.
                _forwardSteps = (steps.Before, steps.Before);
            }
            else
            {
                _forwardSteps = (step, _forwardSteps?.Last ?? 0);
            }
        }

        _previousTimestamp = rawTimestamp;

        // Scale the cumulative count so fractions of a DateTime tick carry into later
        // samples. At 42 MHz the product outgrows 64 bits in less than a day (#1192).
        var elapsedTicks = _elapsedDeviceTicks * TimeSpan.TicksPerSecond / timestampFrequencyHz;
        return baseTime.AddTicks(checked((long)elapsedTicks));
    }

    /// <summary>
    /// Whether the last two steps went out to a wrong count and back again. Together they are then more
    /// than one turn of the counter, and the rest beyond that turn is the time of at least two samples.
    /// A real pause that ends just before a wraparound has a rest shorter than one sample.
    /// </summary>
    private static bool PreviousCountWasWrong(long step, long lastStep, long usualStep)
    {
        var rest = lastStep + step - CounterTurn;
        return usualStep > 0 && rest > usualStep + (usualStep / 2);
    }
}
