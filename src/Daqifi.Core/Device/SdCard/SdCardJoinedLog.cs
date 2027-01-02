using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// The files of one recording as one log. The board goes on in a new file at its size limit and after
/// a write error, and its tick counter runs on, so the counter says how long the pause between two
/// files was.
/// </summary>
internal static class SdCardJoinedLog
{
    /// <inheritdoc cref="SdCardLogFile.Join"/>
    public static SdCardLogSession Join(IReadOnlyList<SdCardLogSession> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Count == 0 || parts.Contains(null!))
        {
            throw new ArgumentException("At least one log is needed, and none can be null.", nameof(parts));
        }

        var first = parts[0];
        if (parts.Count == 1)
        {
            return first;
        }

        if (first.TimestampFrequencyHz == 0 || parts.Any(part => part.TimestampFrequencyHz != first.TimestampFrequencyHz))
        {
            throw new ArgumentException("The logs need one known timestamp frequency, or their pauses can't be measured.", nameof(parts));
        }

        if (parts.Any(part => part.RawAdcCodesScaled != first.RawAdcCodesScaled))
        {
            throw new ArgumentException("Some logs were converted to volts and others were not.", nameof(parts));
        }

        var serials = parts.Select(part => part.DeviceConfig?.DeviceSerialNumber).Where(serial => !string.IsNullOrWhiteSpace(serial));
        if (serials.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
        {
            throw new ArgumentException("The logs are from different devices.", nameof(parts));
        }

        IReadOnlyList<SdCardLogSession> ownParts = [.. parts];
        return new SdCardLogSession(
            first.FileName, first.CreatedDate,
            // The first file can be empty: firmware 3.10.0 often goes on in a new one before it wrote anything.
            parts.Select(part => part.DeviceConfig).FirstOrDefault(config => config != null),
            ReadAsync(ownParts, first.TimestampFrequencyHz))
        {
            TimestampFrequencyHz = first.TimestampFrequencyHz,
            // One log that states the frequency states it for all: they have the same one.
            TimestampFrequencySource = (parts.FirstOrDefault(part => part.TimestampFrequencySource != SdCardTimestampSource.Fallback)
                ?? first).TimestampFrequencySource,
            ObservedAnalogValueCount = parts.Max(part => part.ObservedAnalogValueCount),
            AnalogChannelNumbers = parts.Select(part => part.AnalogChannelNumbers).FirstOrDefault(numbers => numbers != null),
            RawAdcCodesScaled = first.RawAdcCodesScaled,
            FirstAnalogValueUnit = parts.Select(part => part.FirstAnalogValueUnit).FirstOrDefault(unit => unit != null)
        };
    }

    private static async IAsyncEnumerable<SdCardLogEntry> ReadAsync(
        IReadOnlyList<SdCardLogSession> parts, uint ticksPerSecond, [EnumeratorCancellation] CancellationToken ct = default)
    {
        // The last sample with a tick count, with its time in the joined log.
        SdCardLogEntry? last = null;
        DateTime? start = null;
        foreach (var part in parts)
        {
            TimeSpan? shift = last == null ? TimeSpan.Zero : null;
            await foreach (var entry in part.Samples.WithCancellation(ct).ConfigureAwait(false))
            {
                if (shift == null && entry.DeviceTicks != null)
                {
                    shift = last!.Timestamp + Pause(last, entry, start!.Value, ticksPerSecond) - entry.Timestamp;
                }

                // Before the first tick count of a later file, the end of the file before is the best time known.
                var placed = entry with { Timestamp = shift is { } known ? entry.Timestamp + known : last!.Timestamp };
                if (placed.DeviceTicks != null)
                {
                    last = placed;
                    start ??= placed.Timestamp;
                }

                yield return placed;
            }
        }
    }

    /// <summary>The time from the last sample of a file to the first one of the next file.</summary>
    private static TimeSpan Pause(SdCardLogEntry last, SdCardLogEntry next, DateTime start, uint ticksPerSecond)
    {
        var ticks = SdCardTickDelta.Compute(last.DeviceTicks!.Value, next.DeviceTicks!.Value);

        // As inside one file: a digital sample of old firmware can come a little after newer analog
        // samples. But board time is lost at a split, so here only a short step back is one, and none
        // goes back to before the recording. The counter can't tell the rest from a pause of almost one
        // turn. SdCardLogFile.Join says so.
        var back = ToTime((1L << 32) - ticks, ticksPerSecond);
        return back <= LongestStepBack
            && last.Timestamp - back >= start
            && (last.AnalogValues.Count == 0) != (next.AnalogValues.Count == 0)
                ? -back
                : ToTime(ticks, ticksPerSecond);
    }

    private static readonly TimeSpan LongestStepBack = TimeSpan.FromSeconds(1);

    private static TimeSpan ToTime(long ticks, uint ticksPerSecond) =>
        new((long)((Int128)ticks * TimeSpan.TicksPerSecond / ticksPerSecond));
}
