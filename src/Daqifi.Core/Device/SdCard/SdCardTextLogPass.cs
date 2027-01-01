using System;
using System.Collections.Generic;

namespace Daqifi.Core.Device.SdCard;

/// <summary>One sample of a CSV or JSON log as the file states it, before scaling.</summary>
/// <param name="Timestamp">The raw device tick count.</param>
/// <param name="Analog">The analog reading.</param>
/// <param name="DigitalData">The digital state, or <c>null</c> when the log states none for this sample.</param>
/// <param name="AnalogTimestamps">The tick count of each analog value, or <c>null</c> when the format has none.</param>
internal sealed record SdCardTextSample(
    uint Timestamp,
    SdCardAnalogReading Analog,
    uint? DigitalData,
    IReadOnlyList<uint>? AnalogTimestamps = null);

/// <summary>
/// One reading of the samples of a CSV or JSON log: turns each sample into an entry, with its unit,
/// its voltage and its time, and reports the progress. The parsers only read their format.
/// </summary>
/// <param name="config">The configuration to convert raw ADC codes with.</param>
/// <param name="baseTime">The time of the first sample.</param>
/// <param name="clock">Makes times from the tick counts.</param>
/// <param name="leadingUnit">The unit for the samples before the first one that states a unit.</param>
/// <param name="totalBytes">The size of the log, for the progress.</param>
/// <param name="options">The caller's options.</param>
internal sealed class SdCardTextLogPass(
    SdCardDeviceConfiguration config,
    DateTime baseTime,
    SdCardTimestampReconstructor clock,
    SdCardAnalogValueUnit? leadingUnit,
    long totalBytes,
    SdCardParseOptions options)
{
    private const int RowsPerReport = 100;

    /// <summary>The unit of the last sample with a finite value, for the samples that have none.</summary>
    private SdCardAnalogValueUnit? _knownUnit = leadingUnit;

    /// <summary>The unit the header in force states, or <c>null</c> when it states none.</summary>
    public SdCardAnalogValueUnit? StatedUnit { get; set; }

    /// <summary>How far into the log this pass is.</summary>
    public long BytesRead { get; set; }

    /// <summary>How many rows or samples were read.</summary>
    public int RowsRead { get; set; }

    /// <summary>How many rows or objects were lost. A silent drop would cost a user data (issue #884).</summary>
    public int RowsSkipped { get; set; }

    /// <summary>Whether the log ends inside a row or an object.</summary>
    public bool IsTruncated { get; set; }

    /// <summary>Converts one sample.</summary>
    /// <param name="sample">The sample.</param>
    /// <param name="channels">
    /// The channel of each value, or <c>null</c> to take the values by position. Each value is scaled
    /// with its own channel's calibration (issues #849 and #1088), and the entry reports the channels.
    /// </param>
    /// <param name="mayStepBack">See <see cref="SdCardTimestampReconstructor.Advance"/>.</param>
    /// <param name="text">The row or the object that holds the sample, for the message when its unit is unclear.</param>
    public SdCardLogEntry ToEntry(
        SdCardTextSample sample,
        IReadOnlyList<int>? channels,
        bool mayStepBack,
        string text)
    {
        var unit = SdCardAnalogValueUnitRule.Resolve(
            StatedUnit, _knownUnit, sample.Analog, options.IntegerValueUnits, text);
        if (sample.Analog.FiniteValueCount > 0)
        {
            _knownUnit = unit;
        }

        var hasDeviceTimestamp = clock.HasDeviceClock;
        return new SdCardLogEntry
        {
            Timestamp = hasDeviceTimestamp ? clock.Advance(sample.Timestamp, baseTime, mayStepBack) : baseTime,
            AnalogValues = SdCardAnalogScaling.ToVolts(sample.Analog.Values, unit, config, channels),
            DigitalData = sample.DigitalData ?? 0u,
            AnalogTimestamps = sample.AnalogTimestamps,
            HasDeviceTimestamp = hasDeviceTimestamp,
            DeviceTicks = hasDeviceTimestamp ? sample.Timestamp : null,
            SourceAnalogValueUnit = unit,
            HasDigitalData = sample.DigitalData.HasValue,
            AnalogChannelNumbers = SdCardAnalogScaling.EffectiveChannelNumbers(channels, sample.Analog.Values.Count)
        };
    }

    /// <summary>Reports the progress after every hundredth row.</summary>
    public void ReportNowAndThen()
    {
        if (RowsRead % RowsPerReport == 0)
        {
            Report();
        }
    }

    /// <summary>
    /// Reports the progress. At the end of the log this always goes out, so a caller that watches the
    /// progress learns the whole number of skipped rows of a short log too.
    /// </summary>
    public void Report() =>
        options.Progress?.Report(new SdCardParseProgress
        {
            BytesRead = BytesRead,
            TotalBytes = totalBytes,
            MessagesRead = RowsRead,
            RowsSkipped = RowsSkipped,
            TruncatedFinalRow = IsTruncated
        });
}
