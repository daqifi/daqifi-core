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
    /// The time <see cref="Advance"/> returned last, if only the next sample can show whether it is
    /// right. <see langword="null"/> when it is certain.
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
            while (held.TryPeek(out var first) && first.Time is not { IsDecided: false })
            {
                held.Dequeue();
                yield return first.Time == null ? first.Entry : first.Entry with { Timestamp = first.Time.Time };
            }
        }

        // No sample follows that could decide.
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
    /// taken off again. So the sample after the damaged one can be earlier than it. A damaged first
    /// tick count is not found: it looks the same as a pause after the first sample.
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
            Decide(turnTooLong: false, baseTime);
            _elapsedDeviceTicks += unchecked((int)(rawTimestamp - _previousTimestamp.Value));
            _forwardSteps = null;
        }
        else
        {
            var step = SdCardTickDelta.Compute(_previousTimestamp.Value, rawTimestamp);
            if (_undecided is { } undecided)
            {
                var turnTooLong = IsTimeOfTwoSamples(undecided.TicksBeyondTurn, step);
                Decide(turnTooLong, baseTime);
                if (turnTooLong)
                {
                    // The two steps by way of the wrong count say nothing about the rate.
                    _forwardSteps = null;
                }
            }

            _elapsedDeviceTicks += step;
            var (lastStep, stepBefore) = _forwardSteps ?? (0, 0);
            var ticksBeyondTurn = lastStep + step - CounterTurn;
            _forwardSteps = (step, lastStep);
            if (IsTimeOfTwoSamples(ticksBeyondTurn, stepBefore))
            {
                _elapsedDeviceTicks -= CounterTurn;
                _forwardSteps = (stepBefore, stepBefore);
            }
            else if (ticksBeyondTurn > 0)
            {
                // The step before can be missing, at the start of a log, or be a long one itself.
                _undecided = new UndecidedTime(ticksBeyondTurn);
            }
        }

        _previousTimestamp = rawTimestamp;

        return CurrentTime(baseTime);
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
        if (_undecided == null)
        {
            return;
        }

        if (turnTooLong)
        {
            _elapsedDeviceTicks -= CounterTurn;
        }

        _undecided.Decide(CurrentTime(baseTime));
        _undecided = null;
    }

    /// <summary>
    /// Whether two steps that together pass one turn of the counter went out to a wrong count and back.
    /// What is beyond that turn is then the time of at least two samples. After a real pause that ends
    /// just before a wraparound, it is shorter than one sample.
    /// </summary>
    private static bool IsTimeOfTwoSamples(long ticksBeyondTurn, long usualStep) =>
        usualStep > 0 && ticksBeyondTurn > usualStep + (usualStep / 2);

    /// <summary>A time that the next sample decides.</summary>
    private sealed class UndecidedTime(long ticksBeyondTurn)
    {
        public long TicksBeyondTurn { get; } = ticksBeyondTurn;

        public bool IsDecided { get; private set; }

        public DateTime Time { get; private set; }

        public void Decide(DateTime time)
        {
            Time = time;
            IsDecided = true;
        }
    }
}
