namespace Daqifi.Core.Export;

/// <summary>
/// Controls how <see cref="CsvExporter"/> formats a CSV export.
/// </summary>
public sealed class CsvExportOptions
{
    /// <summary>
    /// Gets the field delimiter. Defaults to <c>','</c>. A newline or double-quote is rejected by
    /// <see cref="CsvExporter.ExportAsync"/>.
    /// </summary>
    public char Delimiter { get; init; } = ',';

    /// <summary>
    /// When <see langword="true"/>, the time column contains seconds elapsed since the first sample
    /// (formatted to 7 decimal places, the 100 ns resolution of a tick, for example <c>0.0002842</c>). When <see langword="false"/>, it contains an ISO 8601
    /// round-trip timestamp with its UTC offset (<c>DateTimeOffset.ToString("O")</c>), for example
    /// <c>2026-12-07T10:00:00.0000000-07:00</c>, in <see cref="TimeZone"/>.
    /// </summary>
    public bool UseRelativeTime { get; init; }

    /// <summary>
    /// When <see langword="null"/>, every sample is written as its own row (grouped by timestamp tick).
    /// When set to a positive integer <em>N</em>, one averaged row is written for each <em>N</em>
    /// rows of that export: each cell is the mean of the channel's samples in those <em>N</em>
    /// timestamps.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <em>N</em> counts timestamps, not samples. A timestamp that holds a sample of each of six
    /// channels is one row, so <em>N</em> = 5 averages five rows of each channel, whatever the
    /// channel count. A window never splits a timestamp.
    /// </para>
    /// <para>
    /// The time of an averaged row is the time of the last timestamp in its window. The last
    /// window can hold fewer than <em>N</em> timestamps; it is written all the same. A channel
    /// with no sample in a window gets an empty cell in that row.
    /// </para>
    /// <para>
    /// A sample that is NaN is left out of the mean. A channel with only NaN samples in a window
    /// gets an empty cell. Without averaging, a NaN sample is written as <c>NaN</c>.
    /// </para>
    /// <para>
    /// In 2.1.0 and earlier, <em>N</em> counted the samples of all channels together, so a source with
    /// more than one channel got rows of raw values with an empty cell in each.
    /// </para>
    /// </remarks>
    public int? AverageWindow { get; init; }

    /// <summary>
    /// Gets the time zone absolute times are written in. <see langword="null"/> (the default) is
    /// <see cref="TimeZoneInfo.Local"/>. Has no effect when <see cref="UseRelativeTime"/> is set.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each absolute time is written with its UTC offset, so the file states the instant
    /// whichever zone it is opened in (issue #1103). A sample whose
    /// <see cref="SampleRow.TimestampKind"/> is <see cref="DateTimeKind.Utc"/> or
    /// <see cref="DateTimeKind.Local"/> is converted to this zone. A sample whose kind is
    /// <see cref="DateTimeKind.Unspecified"/> is taken to be a wall-clock time in this zone and
    /// written unchanged, with the offset this zone has at the first such sample. The times of a
    /// recording are its start time plus the elapsed device time, so after a daylight-saving change
    /// they are still at the offset of the start. A recording that starts in the hour that repeats
    /// when daylight-saving time ends gets the offset of the second occurrence, because a wall-clock
    /// time does not say which one it is in.
    /// </para>
    /// <para>
    /// A time whose offset would put it outside the range of <see cref="DateTimeOffset"/> (a
    /// placeholder near <see cref="DateTime.MinValue"/>, say) is written without an offset.
    /// </para>
    /// </remarks>
    public TimeZoneInfo? TimeZone { get; init; }

    /// <summary>
    /// Gets the text of the time column's header. <see langword="null"/> (the default) writes
    /// <c>Time</c>, or <c>Relative Time (s)</c> when <see cref="UseRelativeTime"/> is set.
    /// </summary>
    /// <remarks>
    /// The text is escaped like any other header field (see <see cref="CsvExporter.EscapeField"/>).
    /// </remarks>
    public string? TimeHeader { get; init; }

    /// <summary>
    /// Gets a function that returns the header text of a channel column.
    /// <see langword="null"/> (the default) writes the channel's <see cref="ChannelDescriptor.Key"/>,
    /// followed by the unit in parentheses for an analog column when the source states one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The function is given the channel and the unit of its values: the source's
    /// <see cref="ISampleSource.ValueUnit"/> for an analog column, and <see langword="null"/> for a
    /// column that has no unit (a digital column, or a source that states none). A
    /// <see langword="null"/> return writes the default header for that column.
    /// </para>
    /// <para>
    /// The returned text is a label only and is escaped like any other header field (see
    /// <see cref="CsvExporter.EscapeField"/>). Samples are still matched to their column by
    /// <see cref="ChannelDescriptor.Key"/>, so two columns may share a header.
    /// </para>
    /// </remarks>
    public Func<ChannelDescriptor, string?, string?>? ColumnHeader { get; init; }
}
