using System.Globalization;
using System.Linq;
using System.Text;
using Daqifi.Core.Channel;

namespace Daqifi.Core.Export;

/// <summary>
/// Exports timestamped channel samples to CSV format, writing to any <see cref="TextWriter"/>.
/// Storage concerns are delegated to <see cref="ISampleSource"/>; this class
/// contains only row-formatting and timestamp logic.
/// </summary>
public sealed class CsvExporter
{
    /// <summary>
    /// Exports the samples provided by <paramref name="source"/> as CSV to <paramref name="writer"/>.
    /// </summary>
    /// <param name="source">The data source being exported.</param>
    /// <param name="writer">The destination writer. The caller is responsible for disposing it.</param>
    /// <param name="options">Export formatting options.</param>
    /// <param name="progress">
    /// Optional progress sink that receives values in the range [0, 100].
    /// Reported periodically as samples are processed; always reports 100 on completion.
    /// </param>
    /// <param name="cancellationToken">Token that aborts the export mid-stream.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="source"/>, <paramref name="writer"/>, or <paramref name="options"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <see cref="CsvExportOptions.AverageWindow"/> is set to a value less than or equal to zero.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <see cref="CsvExportOptions.Delimiter"/> is a newline or double-quote, or when two
    /// channels in <see cref="ISampleSource.Channels"/> share a <see cref="ChannelDescriptor.Key"/>. Both are
    /// detected before anything is written to <paramref name="writer"/>.
    /// </exception>
    public async Task ExportAsync(
        ISampleSource source,
        TextWriter writer,
        CsvExportOptions options,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(options);

        if (options.AverageWindow.HasValue && options.AverageWindow.Value <= 0)
            throw new ArgumentOutOfRangeException(
                $"{nameof(options)}.{nameof(CsvExportOptions.AverageWindow)}",
                options.AverageWindow.Value,
                $"{nameof(CsvExportOptions.AverageWindow)} must be greater than zero.");

        ThrowIfInvalidDelimiter(options.Delimiter, $"{nameof(options)}.{nameof(CsvExportOptions.Delimiter)}");

        cancellationToken.ThrowIfCancellationRequested();

        var channels = source.Channels;
        if (channels.Count == 0)
        {
            // Always finalize progress so callers (e.g. UI progress bars) don't
            // stall at <100% when the export is a no-op.
            progress?.Report(100);
            return;
        }

        var channelKeys = channels.Select(c => c.Key).ToList();
        EnsureUniqueKeys(channelKeys);

        await WriteHeaderAsync(writer, HeaderLabels(channels, source.ValueUnit, options.ColumnHeader), options).ConfigureAwait(false);

        var totalSamples = progress != null
            ? await source.GetSampleCountAsync(cancellationToken).ConfigureAwait(false)
            : null;

        if (options.AverageWindow.HasValue)
            await ExportAveragedAsync(source, writer, options, channelKeys, totalSamples, progress, cancellationToken).ConfigureAwait(false);
        else
            await ExportAllSamplesAsync(source, writer, options, channelKeys, totalSamples, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Refuses a source whose columns cannot be told apart.
    /// </summary>
    /// <remarks>
    /// Every <see cref="SampleRow"/> is joined to its column by <see cref="SampleRow.ChannelKey"/>,
    /// so two columns sharing a key would both show whichever value arrived last — a silent merge
    /// that loses one channel's data. Checked before the header so a bad source writes nothing,
    /// whichever export path the options select.
    /// </remarks>
    private static void EnsureUniqueKeys(List<string> channelKeys)
    {
        var seen = new HashSet<string>(channelKeys.Count, StringComparer.Ordinal);
        foreach (var key in channelKeys)
        {
            if (!seen.Add(key))
            {
                throw new ArgumentException(
                    $"The source reports more than one channel with the key '{key}'. Each channel " +
                    "needs a unique key, or their values would be merged into one column.",
                    "source");
            }
        }
    }

    /// <summary>
    /// The header text for each column: the caller's <paramref name="columnHeader"/> text when it
    /// gives one, else the channel's key, and the source's unit after it for an analog column when
    /// the source states one.
    /// </summary>
    /// <remarks>
    /// A header, not a key. <see cref="SampleRow.ChannelKey"/> still matches
    /// <see cref="ChannelDescriptor.Key"/> exactly, so labelling a column cannot move a value
    /// into the wrong one. Only analog columns are labelled: a digital column holds a port value,
    /// which has no unit.
    /// </remarks>
    private static List<string> HeaderLabels(
        IReadOnlyList<ChannelDescriptor> channels,
        string? valueUnit,
        Func<ChannelDescriptor, string?, string?>? columnHeader)
    {
        var labels = new List<string>(channels.Count);
        foreach (var channel in channels)
        {
            var unit = string.IsNullOrWhiteSpace(valueUnit) || channel.ChannelType != ChannelType.Analog
                ? null
                : valueUnit;

            labels.Add(columnHeader?.Invoke(channel, unit)
                       ?? (unit is null ? channel.Key : $"{channel.Key} ({unit})"));
        }

        return labels;
    }

    private static async Task WriteHeaderAsync(TextWriter writer, List<string> labels, CsvExportOptions options)
    {
        var timeHeader = options.TimeHeader ?? (options.UseRelativeTime ? "Relative Time (s)" : "Time");
        await writer.WriteAsync(EscapeCsvField(timeHeader, options.Delimiter)).ConfigureAwait(false);
        foreach (var label in labels)
        {
            await writer.WriteAsync(options.Delimiter).ConfigureAwait(false);
            await writer.WriteAsync(EscapeCsvField(label, options.Delimiter)).ConfigureAwait(false);
        }
        await writer.WriteLineAsync().ConfigureAwait(false);
    }

    private static async Task ExportAllSamplesAsync(
        ISampleSource source,
        TextWriter writer,
        CsvExportOptions options,
        List<string> channelKeys,
        long? totalSamples,
        IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        var sb = new StringBuilder(4 * 1024);
        var fields = new NumberFields(options.Delimiter);
        var zone = options.TimeZone ?? TimeZoneInfo.Local;
        TimeSpan? clockOffset = null;
        long? firstTicks = null;
        long? currentTick = null;
        var row = new RowValues(channelKeys);
        var processed = 0L;
        var reporter = new ProgressReporter(progress, totalSamples);

        await foreach (var sample in source.StreamSamplesAsync(cancellationToken).ConfigureAwait(false))
        {
            firstTicks ??= sample.TimestampTicks;
            clockOffset ??= ClockOffset(sample, zone);

            if (currentTick.HasValue && sample.TimestampTicks != currentTick.Value)
            {
                await WriteTimestampRowAsync(writer, sb, fields, row, currentTick.Value, firstTicks.Value, options, zone, clockOffset).ConfigureAwait(false);
                processed += row.SampleCount;
                reporter.Advance(processed);
                row.Clear();
            }

            currentTick = sample.TimestampTicks;
            row.Add(sample);
        }

        if (currentTick.HasValue)
            await WriteTimestampRowAsync(writer, sb, fields, row, currentTick.Value, firstTicks!.Value, options, zone, clockOffset).ConfigureAwait(false);

        progress?.Report(100);
    }

    private static async Task WriteTimestampRowAsync(
        TextWriter writer,
        StringBuilder sb,
        NumberFields fields,
        RowValues row,
        long ticks,
        long firstTicks,
        CsvExportOptions options,
        TimeZoneInfo zone,
        TimeSpan? clockOffset)
    {
        sb.Clear();
        // Data fields use formulaSafe=false: timestamps and numeric values are
        // internally generated; their leading '-' is a sign on negative numbers,
        // not a formula char.
        sb.Append(EscapeCsvField(
            FormatTimestamp(ticks, row.TimestampKind, firstTicks, options.UseRelativeTime, zone, clockOffset),
            options.Delimiter, formulaSafe: false));

        for (var column = 0; column < row.ColumnCount; column++)
        {
            sb.Append(options.Delimiter);
            if (row.TryGet(column, out var value))
                sb.Append(fields.Of(value));
        }

        sb.AppendLine();
        await writer.WriteAsync(sb.ToString()).ConfigureAwait(false);
    }

    /// <summary>
    /// The field of a number, kept for the next time that the same number comes.
    /// </summary>
    /// <remarks>
    /// To find the shortest text of a double was more than half the time of an export. The values of a channel
    /// come from the steps of its converter, so a recording has few different ones, often repeated. A number
    /// has one possible place, and a new one there replaces the old, so the memory has a limit.
    /// </remarks>
    private sealed class NumberFields(char delimiter)
    {
        private const int PlaceBits = 15;

        private readonly (long Bits, string? Field)[] _places = new (long, string?)[1 << PlaceBits];

        public string Of(double value)
        {
            var bits = BitConverter.DoubleToInt64Bits(value);

            // Fibonacci hashing: the upper bits of the product depend on all bits of the number.
            ref var place = ref _places[(int)(((ulong)bits * 0x9E3779B97F4A7C15UL) >> (64 - PlaceBits))];
            if (place.Field is null || place.Bits != bits)
            {
                place = (bits, EscapeCsvField(value.ToString("G", CultureInfo.InvariantCulture), delimiter, formulaSafe: false));
            }

            return place.Field!;
        }
    }

    /// <summary>The samples of one timestamp, by column. One object serves all rows of an export.</summary>
    private sealed class RowValues(List<string> channelKeys)
    {
        private readonly double[] _values = new double[channelKeys.Count];
        private readonly bool[] _hasValue = new bool[channelKeys.Count];
        private readonly Dictionary<string, int> _columns =
            channelKeys.Select((key, column) => (key, column)).ToDictionary(entry => entry.key, entry => entry.column);

        public int ColumnCount => _values.Length;

        /// <summary>How many samples were added, also those of a channel without a column.</summary>
        public int SampleCount { get; private set; }

        /// <summary>The kind of the first sample's timestamp.</summary>
        public DateTimeKind TimestampKind { get; private set; }

        /// <summary>Adds a sample. The last one of a channel counts.</summary>
        public void Add(SampleRow sample)
        {
            if (SampleCount++ == 0)
                TimestampKind = sample.TimestampKind;

            if (_columns.TryGetValue(sample.ChannelKey, out var column))
            {
                _values[column] = sample.Value;
                _hasValue[column] = true;
            }
        }

        public bool TryGet(int column, out double value)
        {
            value = _values[column];
            return _hasValue[column];
        }

        public void Clear()
        {
            SampleCount = 0;
            Array.Clear(_hasValue);
        }
    }

    private static async Task ExportAveragedAsync(
        ISampleSource source,
        TextWriter writer,
        CsvExportOptions options,
        List<string> channelKeys,
        long? totalSamples,
        IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        var window = options.AverageWindow!.Value;
        var totals = channelKeys.ToDictionary(k => k, _ => 0.0);
        var counts = channelKeys.ToDictionary(k => k, _ => 0);
        var sb = new StringBuilder(4 * 1024);
        var fields = new NumberFields(options.Delimiter);
        var zone = options.TimeZone ?? TimeZoneInfo.Local;
        TimeSpan? clockOffset = null;
        long? firstTicks = null;
        long lastTick = 0;
        var lastKind = DateTimeKind.Unspecified;
        // Timestamps (rows of the all-samples export) in the current window, not samples: one
        // timestamp holds a sample of each channel, so a count of samples closed a window in the
        // middle of a timestamp and split its values over two rows.
        var windowRows = 0;
        var processed = 0L;
        var reporter = new ProgressReporter(progress, totalSamples);

        await foreach (var sample in source.StreamSamplesAsync(cancellationToken).ConfigureAwait(false))
        {
            // A new timestamp starts a row of the all-samples export (the same rule as
            // ExportAllSamplesAsync). When the window already holds a full set of rows, write it
            // before this sample goes into the next one.
            if (!firstTicks.HasValue || sample.TimestampTicks != lastTick)
            {
                if (windowRows == window)
                {
                    await WriteAveragedRowAsync(writer, sb, fields, channelKeys, totals, counts, lastTick, lastKind, firstTicks!.Value, options, zone, clockOffset).ConfigureAwait(false);

                    foreach (var key in channelKeys)
                    {
                        totals[key] = 0.0;
                        counts[key] = 0;
                    }
                    windowRows = 0;
                }

                windowRows++;
            }

            firstTicks ??= sample.TimestampTicks;
            clockOffset ??= ClockOffset(sample, zone);
            lastTick = sample.TimestampTicks;
            lastKind = sample.TimestampKind;

            // NaN is "no valid reading"; added to the total it would blank the whole window.
            if (!double.IsNaN(sample.Value) && totals.ContainsKey(sample.ChannelKey))
            {
                totals[sample.ChannelKey] += sample.Value;
                counts[sample.ChannelKey]++;
            }

            processed++;
            reporter.Advance(processed);
        }

        // Flush the last window, full or not.
        if (windowRows > 0)
            await WriteAveragedRowAsync(writer, sb, fields, channelKeys, totals, counts, lastTick, lastKind, firstTicks!.Value, options, zone, clockOffset).ConfigureAwait(false);

        progress?.Report(100);
    }

    private static async Task WriteAveragedRowAsync(
        TextWriter writer,
        StringBuilder sb,
        NumberFields fields,
        List<string> channelKeys,
        Dictionary<string, double> totals,
        Dictionary<string, int> counts,
        long lastTick,
        DateTimeKind lastKind,
        long firstTicks,
        CsvExportOptions options,
        TimeZoneInfo zone,
        TimeSpan? clockOffset)
    {
        sb.Clear();
        sb.Append(EscapeCsvField(
            FormatTimestamp(lastTick, lastKind, firstTicks, options.UseRelativeTime, zone, clockOffset),
            options.Delimiter, formulaSafe: false));

        foreach (var key in channelKeys)
        {
            sb.Append(options.Delimiter);
            if (counts[key] > 0)
                sb.Append(fields.Of(totals[key] / counts[key]));
        }

        sb.AppendLine();
        await writer.WriteAsync(sb.ToString()).ConfigureAwait(false);
    }

    /// <summary>
    /// Formats a tick value as an absolute ISO 8601 string or relative seconds string.
    /// Ticks that are out of the valid <see cref="DateTime"/> range are rendered as <c>INVALID({ticks})</c>
    /// in both modes. ticks==0 (DateTime.MinValue, 0001-01-01 00:00:00) is a legal
    /// value and IS rendered through the formatter; only negative ticks are invalid.
    /// </summary>
    private static string FormatTimestamp(
        long ticks,
        DateTimeKind kind,
        long firstTicks,
        bool useRelativeTime,
        TimeZoneInfo zone,
        TimeSpan? clockOffset)
    {
        if (ticks < 0 || ticks > DateTime.MaxValue.Ticks)
            return $"INVALID({ticks})";

        if (useRelativeTime)
            return FormatRelative(ticks, firstTicks);

        return FormatAbsolute(ticks, kind, zone, clockOffset);
    }

    /// <summary>
    /// Writes the seconds since the first sample with 7 decimal places: one digit per 100 ns tick,
    /// the same resolution as the absolute time. 3 decimal places gave rows the same time at any
    /// rate above 1 kHz (issue #1181).
    /// </summary>
    /// <remarks>
    /// The arithmetic is in <see cref="decimal"/>, so the result is exact (no binary rounding of a
    /// <see cref="double"/>) and the difference cannot overflow when the first sample has an
    /// invalid (negative) tick value.
    /// </remarks>
    private static string FormatRelative(long ticks, long firstTicks) =>
        (((decimal)ticks - firstTicks) / TimeSpan.TicksPerSecond).ToString("F7", CultureInfo.InvariantCulture);

    /// <summary>
    /// The one UTC offset for the wall-clock times of an export, from its first sample that has one:
    /// a recording's times are its start time plus the elapsed device time, so they do not follow a
    /// daylight-saving change. <see langword="null"/> for a sample that has no such time.
    /// </summary>
    private static TimeSpan? ClockOffset(SampleRow sample, TimeZoneInfo zone) =>
        sample.TimestampKind == DateTimeKind.Unspecified
        && sample.TimestampTicks >= 0 && sample.TimestampTicks <= DateTime.MaxValue.Ticks
            ? zone.GetUtcOffset(new DateTime(sample.TimestampTicks))
            : null;

    /// <summary>
    /// Writes the time with its UTC offset in <paramref name="zone"/>, so a reader in any other
    /// zone gets the same instant back (issue #1103).
    /// </summary>
    /// <remarks>
    /// UTC and local ticks name an instant and are converted to <paramref name="zone"/>.
    /// Unspecified ticks are taken to be a wall-clock time in <paramref name="zone"/> and keep
    /// their clock reading, with <paramref name="clockOffset"/>. A time whose offset would carry it outside the range of
    /// <see cref="DateTimeOffset"/> is written with no offset, as every time was before.
    /// </remarks>
    private static string FormatAbsolute(long ticks, DateTimeKind kind, TimeZoneInfo zone, TimeSpan? clockOffset)
    {
        var clock = new DateTime(ticks, DateTimeKind.Unspecified);
        try
        {
            var time = kind switch
            {
                DateTimeKind.Utc => TimeZoneInfo.ConvertTime(new DateTimeOffset(clock, TimeSpan.Zero), zone),
                DateTimeKind.Local => TimeZoneInfo.ConvertTime(
                    new DateTimeOffset(clock, TimeZoneInfo.Local.GetUtcOffset(clock)), zone),
                _ => new DateTimeOffset(clock, clockOffset ?? zone.GetUtcOffset(clock)),
            };

            return time.ToString("O", CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            return clock.ToString("O", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Escapes one CSV field the way <see cref="ExportAsync"/> escapes its headers: RFC 4180
    /// quoting, and optional neutralization of text a spreadsheet would run as a formula.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For a client that writes rows of its own beside Core's — a title row, a footer — and needs
    /// them to read back the same way. The field is quoted when it holds the delimiter, a
    /// double-quote, a carriage return or a line feed, or starts or ends with white space; a
    /// double-quote inside it is doubled.
    /// </para>
    /// <para>
    /// With <paramref name="formulaSafe"/> set, a field whose first non-white-space character is
    /// <c>=</c>, <c>+</c>, <c>-</c> or <c>@</c> is given a leading <c>'</c>, so a spreadsheet shows
    /// it as text. Clear it for a number, whose leading <c>-</c> is a sign.
    /// </para>
    /// </remarks>
    /// <param name="value">The field text.</param>
    /// <param name="delimiter">The delimiter of the file. A newline or double-quote is rejected.</param>
    /// <param name="formulaSafe">Whether to neutralize text a spreadsheet would run as a formula.</param>
    /// <returns>The escaped field, ready to write between delimiters.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="delimiter"/> is a newline or double-quote.</exception>
    public static string EscapeField(string value, char delimiter, bool formulaSafe = true)
    {
        ArgumentNullException.ThrowIfNull(value);
        ThrowIfInvalidDelimiter(delimiter, nameof(delimiter));
        return EscapeCsvField(value, delimiter, formulaSafe);
    }

    private static void ThrowIfInvalidDelimiter(char delimiter, string paramName)
    {
        // The double-quote is reserved as the RFC 4180 quoting character used by
        // EscapeCsvField, so allowing it as the delimiter would produce ambiguous,
        // unparseable output. Newlines would split fields across rows.
        if (delimiter is '"' or '\r' or '\n')
        {
            // Format the bad value as a code point so a stray '\r' or '\n' doesn't break the
            // exception message into multiple log lines.
            throw new ArgumentException(
                $"Delimiter must not be a newline or double-quote (got U+{(int)delimiter:X4}).",
                paramName);
        }
    }

    /// <summary>
    /// RFC 4180 quoting + optional spreadsheet formula-injection neutralization.
    /// </summary>
    /// <param name="value">The field value to escape.</param>
    /// <param name="delimiter">The current CSV delimiter (validated by caller).</param>
    /// <param name="formulaSafe">
    /// When true (default — header fields where channel names are user-controlled),
    /// prefix a literal <c>'</c> on values whose first non-whitespace character is
    /// <c>=</c>, <c>+</c>, <c>-</c>, or <c>@</c> so spreadsheet apps don't evaluate
    /// the field as a formula. When false (data fields — internally generated
    /// timestamps and numeric values), formula mitigation is skipped so legitimate
    /// negative numbers like <c>-1.23</c> aren't clobbered into <c>'-1.23</c>.
    /// </param>
    /// <returns>The escaped field, ready to write between delimiters.</returns>
    private static string EscapeCsvField(string value, char delimiter, bool formulaSafe = true)
    {
        if (formulaSafe && !string.IsNullOrEmpty(value))
        {
            // Skip ALL Unicode whitespace, not just ' ' and '\t'. CSV
            // formula-injection PoCs use NBSP (U+00A0), thin spaces, line
            // separator (U+2028), etc. before '=' to evade trim-based
            // checks; spreadsheets still treat the resulting cell as a
            // formula. char.IsWhiteSpace covers the full Unicode set.
            var i = 0;
            while (i < value.Length && char.IsWhiteSpace(value[i]))
                i++;
            if (i < value.Length && "=+-@".IndexOf(value[i]) >= 0)
            {
                value = "'" + value;
            }
        }

        var mustQuote = false;

        // Quote fields with leading or trailing whitespace — many CSV
        // parsers (Excel, Google Sheets, pandas with default options) trim
        // unquoted whitespace and silently lose it. Quoting preserves the
        // exact value through round-trip.
        if (value.Length > 0 && (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1])))
        {
            mustQuote = true;
        }

        if (!mustQuote)
        {
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                if (c == delimiter || c == '"' || c == '\r' || c == '\n')
                {
                    mustQuote = true;
                    break;
                }
            }
        }

        if (mustQuote)
        {
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
        return value;
    }

    /// <summary>
    /// Reports a percentage when the running sample count has passed the next multiple of
    /// <see cref="Step"/> and the percentage is larger than the last one reported. Capped at 99,
    /// so that only completion reports 100.
    /// </summary>
    /// <remarks>
    /// Passes, not equals. The all-samples export adds a whole timestamp row at a time, so after
    /// one short row (a timestamp that is missing channels) the count can step over every later
    /// multiple, and a test for an exact multiple never reported again (#1213). The averaged
    /// export adds one sample at a time, so for it the two tests are the same.
    /// <para>
    /// The percentage test keeps the number of reports down: at most one per <see cref="Step"/>
    /// samples, and one per percent (0 to 99) before the final 100, however large the export is.
    /// </para>
    /// </remarks>
    private sealed class ProgressReporter(IProgress<int>? progress, long? total)
    {
        private const long Step = 5000;
        private long _nextReportAt = Step;
        private int _lastPercent = -1;

        public void Advance(long processed)
        {
            if (progress == null || total is not > 0 || processed < _nextReportAt)
                return;

            // The next multiple after this count, however many this row passed, so that one
            // row never reports more than once.
            _nextReportAt = (processed / Step + 1) * Step;

            var percent = Math.Min(99, (int)((double)processed / total.Value * 100));
            if (percent <= _lastPercent)
                return;

            _lastPercent = percent;
            progress.Report(percent);
        }
    }
}
