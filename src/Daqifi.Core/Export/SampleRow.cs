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
    /// Ticks alone do not say which time zone they are in. <see cref="CsvExporter"/> uses this to
    /// write the right UTC offset (issue #1103).
    /// </para>
    /// <para>
    /// Core's sources never hand over local ticks: a live sample is stamped with host local time,
    /// and they convert it to UTC first. Local ticks cannot tell apart the two occurrences of the
    /// hour that repeats when daylight-saving time ends, so the first would be read an hour late;
    /// the <see cref="DateTime"/> still can, until its ticks are taken. An SD-card sample whose
    /// session start time is UTC or unspecified keeps that kind.
    /// </para>
    /// <para>
    /// <see cref="DateTimeKind.Unspecified"/> ticks are written as wall-clock times in
    /// <see cref="CsvExportOptions.TimeZone"/>.
    /// </para>
    /// </remarks>
    public DateTimeKind TimestampKind { get; init; }

    /// <summary>
    /// A row stamped with <paramref name="timestamp"/>, converted to UTC first when it is local
    /// so that a time in the repeated daylight-saving hour keeps its instant.
    /// </summary>
    internal static SampleRow At(DateTime timestamp, string channelKey, double value)
    {
        if (timestamp.Kind == DateTimeKind.Local)
        {
            timestamp = timestamp.ToUniversalTime();
        }

        return new SampleRow(timestamp.Ticks, channelKey, value) { TimestampKind = timestamp.Kind };
    }
}
