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
    /// the <see cref="DateTime"/> still can, until its ticks are taken. They convert a whole
    /// stream session with the UTC offset of its start: its times are one start time plus the
    /// elapsed device time, so they do not follow a daylight-saving change. A live stream that
    /// starts again within a recording is a new session. An SD-card sample whose session start time
    /// is UTC or unspecified keeps that kind.
    /// </para>
    /// <para>
    /// <see cref="DateTimeKind.Unspecified"/> ticks are written as wall-clock times in
    /// <see cref="CsvExportOptions.TimeZone"/>, with the UTC offset that zone has at the first of them.
    /// </para>
    /// </remarks>
    public DateTimeKind TimestampKind { get; init; }

    /// <summary>
    /// A row stamped with <paramref name="timestamp"/>, converted to UTC first when it is local
    /// so that a recording across a daylight-saving change keeps its instants.
    /// </summary>
    /// <param name="timestamp">The time of the sample.</param>
    /// <param name="channelKey">The key of the sample's channel.</param>
    /// <param name="value">The value of the sample.</param>
    /// <param name="localToUtc">The host's conversion of a local time to UTC.</param>
    /// <param name="localOffset">
    /// The UTC offset of the session's local times, or <see langword="null"/> until the first one
    /// sets it.
    /// </param>
    internal static SampleRow At(
        DateTime timestamp,
        string channelKey,
        double value,
        Func<DateTime, DateTime> localToUtc,
        ref TimeSpan? localOffset)
    {
        if (timestamp.Kind == DateTimeKind.Local)
        {
            localOffset ??= timestamp - localToUtc(timestamp);
            timestamp = new DateTime(
                Math.Clamp(timestamp.Ticks - localOffset.Value.Ticks, 0, DateTime.MaxValue.Ticks), DateTimeKind.Utc);
        }

        return new SampleRow(timestamp.Ticks, channelKey, value) { TimestampKind = timestamp.Kind };
    }
}
