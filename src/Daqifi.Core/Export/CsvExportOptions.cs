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
    /// When set to a positive integer <em>N</em>, samples are accumulated in a rolling window of <em>N</em>
    /// total samples (across all channels) and one averaged row is written per window.
    /// </summary>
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
    /// written unchanged, with this zone's offset at that time.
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
