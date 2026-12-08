namespace Daqifi.Core.Export;

/// <summary>
/// Represents a single data point — one channel value at one point in time.
/// </summary>
/// <param name="TimestampTicks">
/// The <see cref="DateTime.Ticks"/> value for this sample, in the time zone that
/// <see cref="TimestampKind"/> names.
/// The stream from <see cref="ISampleSource.StreamSamplesAsync"/> must be ordered by this value ascending.
/// </param>
/// <param name="ChannelKey">
/// The composite channel identifier in the format <c>{DeviceName}:{DeviceSerialNumber}:{ChannelName}</c>.
/// Must match a key returned by <see cref="ISampleSource.Channels"/>.
/// </param>
/// <param name="Value">The numeric value of the sample.</param>
public readonly record struct SampleRow(long TimestampTicks, string ChannelKey, double Value)
{
    /// <summary>
    /// Gets the <see cref="DateTime.Kind"/> of <see cref="TimestampTicks"/>: whether the ticks are
    /// UTC, host local time, or unspecified. Defaults to <see cref="DateTimeKind.Unspecified"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Ticks alone do not say which time zone they are in. Core's sources set this from the
    /// <see cref="DateTime"/> each sample carries: a live sample is stamped with host local time,
    /// and an SD-card sample takes the kind of its session's start time, which is UTC when the log
    /// gives no date. <see cref="CsvExporter"/> uses it to write the right UTC offset (issue #1103).
    /// </para>
    /// <para>
    /// <see cref="DateTimeKind.Unspecified"/> ticks are written as wall-clock times in
    /// <see cref="CsvExportOptions.TimeZone"/>.
    /// </para>
    /// </remarks>
    public DateTimeKind TimestampKind { get; init; }
}
