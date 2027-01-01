using System;
using System.Collections.Generic;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Represents a complete parsed SD card log file.
/// </summary>
public sealed class SdCardLogSession
{
    /// <summary>
    /// Gets the source file name.
    /// </summary>
    public string FileName { get; }

    /// <summary>
    /// Gets the file creation date, parsed from the filename pattern <c>log_YYYYMMDD_HHMMSS.bin</c>
    /// or provided via parse options.
    /// </summary>
    public DateTime? CreatedDate { get; }

    /// <summary>
    /// Gets the device configuration extracted from the first status message, if present.
    /// </summary>
    public SdCardDeviceConfiguration? DeviceConfig { get; }

    /// <summary>
    /// Gets streaming access to sample data. Samples are produced lazily as the file is read.
    /// </summary>
    /// <remarks>
    /// Nothing is decoded until this is enumerated, and the log is re-read from the start on
    /// each enumeration, so the source must still be readable: a session parsed from a path
    /// needs the file to still exist, and a session parsed from a stream needs that stream
    /// still open and left alone. Enumerate a stream-backed session's samples one at a time —
    /// a stream has a single read position, so a second, overlapping enumeration throws
    /// rather than silently interleaving reads.
    /// </remarks>
    public IAsyncEnumerable<SdCardLogEntry> Samples { get; }

    /// <summary>
    /// Gets the timestamp clock frequency in Hz that was actually used to convert this log's
    /// raw tick counts into times, or <c>0</c> when no conversion was possible.
    /// </summary>
    /// <remarks>
    /// Read this together with <see cref="TimestampFrequencySource"/>. A frequency that does
    /// not match the recording device rescales every timestamp in the session by a constant
    /// factor, and nothing in the sample data reveals it.
    /// </remarks>
    public uint TimestampFrequencyHz { get; init; }

    /// <summary>
    /// Gets where <see cref="TimestampFrequencyHz"/> came from.
    /// </summary>
    /// <remarks>
    /// <see cref="SdCardTimestampSource.Fallback"/> means the frequency was a guess supplied by
    /// the caller rather than a figure reported by the file or the device, so the timestamps
    /// should not be trusted as absolute elapsed time.
    /// </remarks>
    public SdCardTimestampSource TimestampFrequencySource { get; init; }

    /// <summary>
    /// Gets how many analog values an entry of this log was seen to carry, or <c>0</c> when no
    /// entry carrying values was seen.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the width of the data, not a figure the file states. It is what
    /// <see cref="Daqifi.Core.Export.SdCardLogSessionExtensions.AsSampleSource"/> reads
    /// the export's column count from when the log carries no configuration block to state
    /// <see cref="SdCardDeviceConfiguration.AnalogPortCount"/>. A protobuf log normally carries
    /// none, and taking the column count as zero there discarded every analog reading in the
    /// file while reporting a successful export (issue #902).
    /// </para>
    /// <para>
    /// The protobuf path has to measure this. A CSV log names its columns in its header, so there it
    /// is the number of analog columns, even when the first entries are missing a channel, and
    /// <c>0</c> only when no entry of the log carries values. It stays <c>0</c> for a CSV log with no
    /// column header, where nothing states the width.
    /// </para>
    /// <para>
    /// A JSON log does not state its width, and an entry can be missing a channel. So there it is the
    /// number of channels named by the readings up to the first one in which every value is finite and
    /// by the 512 after that one. A channel that first appears later gets no export column, and
    /// <see cref="Daqifi.Core.Export.SdCardLogSampleSource.UnmappedAnalogValueCount"/> counts its
    /// values.
    /// </para>
    /// <para>
    /// For a protobuf log it is the widest entry seen while the configuration scan ran, so it is bounded by
    /// <see cref="SdCardParseOptions.ConfigurationScanMessageLimit"/> rather than by the file's
    /// length. A log whose first values appear beyond that window still exports short, and
    /// <see cref="Daqifi.Core.Export.SdCardLogSampleSource.DroppedAnalogColumns"/> is
    /// what reports it.
    /// </para>
    /// <para>
    /// An entry can be missing a channel. When the file names its channels, this is at least their
    /// number; otherwise the scan of a protobuf log reads on past entries that say they are short, to
    /// a full one. If it finds none, this is the fewest channels those entries allow (issue #1255).
    /// <see cref="SdCardParseOptions.AnalogChannelNumbers"/> never changes it, so it can be used to
    /// check that a list fits the log.
    /// </para>
    /// </remarks>
    public int ObservedAnalogValueCount { get; init; }

    /// <summary>
    /// Gets the channel number of each analog value in an entry, in the order
    /// <see cref="SdCardLogEntry.AnalogValues"/> holds them, or <c>null</c> when neither the file
    /// nor <see cref="SdCardParseOptions.AnalogChannelNumbers"/> named them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An entry holds one value per enabled channel, so a log of AI5 alone holds one value per
    /// entry, and only this list says it is AI5 (issue #1088). It comes from the file when the
    /// file names its channels — the CSV column header, the JSON <c>"ch"</c> field, or an
    /// enabled-channel mask in a <c>.bin</c> status message — and otherwise from
    /// <see cref="SdCardParseOptions.AnalogChannelNumbers"/>. Each raw ADC code was scaled with
    /// the coefficients of the channel this list names for its position.
    /// </para>
    /// <para>
    /// <c>null</c> means the values were taken as AI0, AI1, AI2… by position, for naming and for
    /// scaling. That is right only for a log whose enabled channels start at AI0 with no gaps.
    /// </para>
    /// <para>
    /// For a JSON log this is the channels of the readings that
    /// <see cref="ObservedAnalogValueCount"/> counts. A JSON log names the channels reading by
    /// reading, and one reading can name different ones or fewer. Read
    /// <see cref="SdCardLogEntry.AnalogChannelNumbers"/> to label each entry's values; it is
    /// exact for every format.
    /// </para>
    /// </remarks>
    public IReadOnlyList<int>? AnalogChannelNumbers { get; init; }

    /// <summary>
    /// Gets a value indicating whether <see cref="AnalogChannelNumbers"/> comes from the
    /// enabled-channel mask of a <c>.bin</c> log, so it is every analog channel of the log. A caller's
    /// list can be short or belong to another recording.
    /// </summary>
    internal bool NamesEveryAnalogChannel { get; init; }

    /// <summary>
    /// Gets a value indicating whether an entry whose
    /// <see cref="SdCardLogEntry.SourceAnalogValueUnit"/> is
    /// <see cref="SdCardAnalogValueUnit.RawAdcCodes"/> holds volts (<c>true</c>), or the ADC
    /// codes unchanged (<c>false</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The parse converts ADC codes to volts only when it has a device configuration with an
    /// ADC resolution (<see cref="SdCardDeviceConfiguration.FullScaleCount"/>), from the file or
    /// from <see cref="SdCardParseOptions.ConfigurationOverride"/>. Without one it passes the
    /// codes through, and the entry's unit alone cannot tell a code of 2 from a reading of 2 V
    /// (issue #1100).
    /// </para>
    /// <para>
    /// This says nothing about an entry in <see cref="SdCardAnalogValueUnit.Volts"/> or
    /// <see cref="SdCardAnalogValueUnit.Millivolts"/>: the device calibrated those itself, and
    /// they are volts either way.
    /// </para>
    /// </remarks>
    public bool RawAdcCodesScaled { get; init; }

    /// <summary>
    /// Gets the unit the file holds its first finite analog reading in, or <c>null</c> when the parse
    /// does not know it before the samples are read. The JSON parser sets it, and the CSV parser does when
    /// the log's header states the unit.
    /// </summary>
    internal SdCardAnalogValueUnit? FirstAnalogValueUnit { get; init; }

    /// <summary>
    /// Initializes a new instance of the <see cref="SdCardLogSession"/> class.
    /// </summary>
    /// <param name="fileName">The source file name.</param>
    /// <param name="createdDate">The file creation date.</param>
    /// <param name="deviceConfig">Device configuration from status message.</param>
    /// <param name="samples">Async enumerable of parsed sample entries.</param>
    public SdCardLogSession(
        string fileName,
        DateTime? createdDate,
        SdCardDeviceConfiguration? deviceConfig,
        IAsyncEnumerable<SdCardLogEntry> samples)
    {
        FileName = fileName ?? throw new ArgumentNullException(nameof(fileName));
        Samples = samples ?? throw new ArgumentNullException(nameof(samples));
        CreatedDate = createdDate;
        DeviceConfig = deviceConfig;
    }
}
