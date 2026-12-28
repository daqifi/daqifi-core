using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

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

    /// <summary>
    /// How many samples <see cref="ReadAsync"/> holds back at most. Samples without a tick count of
    /// their own decide nothing, and a log can go on with them to its end.
    /// </summary>
    private const int MaxHeldSamples = 16;

    /// <summary>
    /// The time <see cref="Advance"/> returned last, if the next sample can still show that it is
    /// wrong. <see langword="null"/> when it is certain.
    /// </summary>
    private UndecidedTime? _undecided;

    /// <summary>
    /// Reads the samples of a log with a new clock, and holds a sample back while its time is undecided.
    /// </summary>
    /// <param name="timestampFrequencyHz">Device ticks per second, or zero when unknown.</param>
    /// <param name="open">Starts reading. The samples get their times from the clock it is given.</param>
    /// <param name="ct">Cancels the reading.</param>
    public static async IAsyncEnumerable<SdCardLogEntry> ReadAsync(
        uint timestampFrequencyHz,
        Func<SdCardTimestampReconstructor, IAsyncEnumerable<SdCardLogEntry>> open,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var clock = ForTimestampFrequency(timestampFrequencyHz);
        var held = new Queue<(SdCardLogEntry Entry, UndecidedTime? Time)>();
        await foreach (var entry in open(clock).WithCancellation(ct).ConfigureAwait(false))
        {
            var undecided = entry.HasDeviceTimestamp ? clock._undecided : null;
            if (held.Count == 0 && undecided == null)
            {
                yield return entry;
                continue;
            }

            held.Enqueue((entry, undecided));
            if (held.Count == MaxHeldSamples)
            {
                clock.KeepUndecidedTime();
            }

            while (held.TryPeek(out var first) && first.Time is not { IsDecided: false })
            {
                held.Dequeue();
                yield return first.Time?.Corrected is { } time ? first.Entry with { Timestamp = time } : first.Entry;
            }
        }

        // No sample follows that could decide, so the time from the samples before stays.
        foreach (var (entry, _) in held)
        {
            yield return entry;
        }
    }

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
    /// taken off again. So the sample after the damaged one can be earlier than it. The turn stays when
    /// the time without it does not fit the samples around it, because it can be the time of real pauses.
    /// A damaged first tick count is not found: it looks the same as a pause after the first sample.
    /// Nor is a damaged second one if the fourth sample is missing, as no step then shows the rate.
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
            KeepUndecidedTime();
            _elapsedDeviceTicks += unchecked((int)(rawTimestamp - _previousTimestamp.Value));
            _forwardSteps = null;
        }
        else
        {
            var step = SdCardTickDelta.Compute(_previousTimestamp.Value, rawTimestamp);
            if (_undecided is { } undecided)
            {
                // The shorter of the steps around the two is the usual one. The other can be a pause.
                var usualStep = undecided.StepBefore == 0 || (step > 0 && step < undecided.StepBefore)
                    ? step
                    : undecided.StepBefore;
                var turnTooLong = IsTimeOfAFewSamples(undecided.TicksBeyondTurn, usualStep);
                Decide(turnTooLong, baseTime);
                _forwardSteps = turnTooLong ? (usualStep, usualStep) : undecided.Steps;
            }

            _elapsedDeviceTicks += step;
            var (lastStep, stepBefore) = _forwardSteps ?? (0, 0);
            var ticksBeyondTurn = lastStep + step - CounterTurn;
            _forwardSteps = (step, lastStep);
            if (ticksBeyondTurn > 0)
            {
                var turnTooLong = IsTimeOfAFewSamples(ticksBeyondTurn, stepBefore);
                if (turnTooLong)
                {
                    _elapsedDeviceTicks -= CounterTurn;
                }

                // The step before can be missing, at the start of a log, or be a pause itself.
                _undecided = new UndecidedTime((step, lastStep), stepBefore, turnTooLong);
            }
        }

        _previousTimestamp = rawTimestamp;

        return CurrentTime(baseTime);
    }

    /// <summary>Settles an undecided time as it is, without waiting for the next sample.</summary>
    private void KeepUndecidedTime()
    {
        if (_undecided is { } undecided)
        {
            _undecided = null;
            undecided.Keep();
            if (undecided.IsTurnTakenOff)
            {
                _forwardSteps = (undecided.StepBefore, undecided.StepBefore);
            }
        }
    }

    private DateTime CurrentTime(DateTime baseTime)
    {
        // Scale the cumulative count so fractions of a DateTime tick carry into later
        // samples. At 42 MHz the product outgrows 64 bits in less than a day (#1192).
        var elapsedTicks = _elapsedDeviceTicks * TimeSpan.TicksPerSecond / timestampFrequencyHz;
        return baseTime.AddTicks(checked((long)elapsedTicks));
    }

    /// <summary>Settles the time of the sample before, if it was undecided.</summary>
    private void Decide(bool turnTooLong, DateTime baseTime)
    {
        if (_undecided == null || turnTooLong == _undecided.IsTurnTakenOff)
        {
            KeepUndecidedTime();
            return;
        }

        _elapsedDeviceTicks += turnTooLong ? -CounterTurn : CounterTurn;
        _undecided.Correct(CurrentTime(baseTime));
        _undecided = null;
    }

    /// <summary>
    /// Whether two steps that together pass one turn of the counter went out to a wrong count and back.
    /// What is beyond that turn is then the time of two samples, or of a few when some are missing.
    /// After a real pause that ends just before a wraparound it is shorter than one sample, and after
    /// two real pauses it is nearly always much longer.
    /// </summary>
    private static bool IsTimeOfAFewSamples(long ticksBeyondTurn, long usualStep) =>
        2 * ticksBeyondTurn > 3 * usualStep && 2 * ticksBeyondTurn < 9 * usualStep;

    /// <summary>A time that the next sample decides.</summary>
    /// <param name="steps">The two steps that together pass one turn of the counter, the newest first.</param>
    /// <param name="stepBefore">The step before those two, or zero when unknown.</param>
    /// <param name="isTurnTakenOff">Whether the time so far is without that turn.</param>
    private sealed class UndecidedTime((long Last, long Before) steps, long stepBefore, bool isTurnTakenOff)
    {
        public (long Last, long Before) Steps { get; } = steps;

        public long StepBefore { get; } = stepBefore;

        public bool IsTurnTakenOff { get; } = isTurnTakenOff;

        public long TicksBeyondTurn => Steps.Last + Steps.Before - CounterTurn;

        public bool IsDecided { get; private set; }

        /// <summary>The right time, or <see langword="null"/> when the sample already has it.</summary>
        public DateTime? Corrected { get; private set; }

        public void Keep() => IsDecided = true;

        public void Correct(DateTime time)
        {
            Corrected = time;
            IsDecided = true;
        }
    }
}
