using System.Globalization;
using System.Security.Cryptography;

namespace Daqifi.Mcp;

/// <summary>
/// Answers questions about a capture from its CSV file, so an agent does not have to read the rows:
/// the figures of a time window, and where a channel crossed a threshold.
/// </summary>
/// <remarks>
/// Every query reads the whole file and compares its hash with the one it was written with, so an
/// answer is always about the data that <see cref="CaptureResult.Sha256"/> names. Times are
/// milliseconds from the first row, by the device's clock. Inside they are whole ticks of 100 ns, as in
/// the file: 0.3 ms divided by 0.1 ms is less than 3 in floating point, and a row on an edge would move.
/// </remarks>
internal static class CaptureQueries
{
    /// <summary>Most parts one <c>measure_capture</c> window is divided into.</summary>
    internal const int MaxSlices = 100;

    /// <summary>Most events one <c>find_capture_events</c> result lists.</summary>
    internal const int MaxEvents = 100;

    /// <summary>The columns before the channels: the time and the device's clock ticks.</summary>
    private const int LeadingCells = 2;

    internal static CaptureMeasurement Measure(
        CaptureResult capture, IReadOnlyList<string>? columns, double startMs, double? endMs, int slices,
        CancellationToken cancellationToken)
    {
        var wanted = columns is { Count: > 0 }
            ? columns.Distinct().Select(c => ColumnIndex(capture, c)).ToList()
            : Enumerable.Range(0, capture.Columns.Count).ToList();
        var window = Window.For(capture, startMs, endMs);
        var count = Math.Clamp(slices, 1, MaxSlices);
        var width = window.End - window.Start;
        var rows = new long[count];
        var figures = Enumerable.Range(0, count)
            .Select(_ => wanted.Select(_ => new RunningStatistics()).ToArray())
            .ToArray();

        long? previous = null;
        var gap = 0L;
        ReadRows(capture, window, cancellationToken, (at, values) =>
        {
            gap = Math.Max(gap, at - previous ?? 0);
            previous = at;
            var slice = width > 0 ? (int)Math.Min((at - window.Start) * count / width, count - 1) : 0;
            rows[slice]++;
            for (var i = 0; i < wanted.Count; i++)
            {
                if (values[wanted[i]] is { } value)
                {
                    figures[slice][i].Add(value, ToMs(at));
                }
            }
        });

        return new CaptureMeasurement(
            capture.CaptureId!,
            ToMs(window.Start),
            ToMs(window.End),
            rows.Sum(),
            ToMs(gap),
            figures.Select((slice, s) => new CaptureSlice(
                EdgeMs(s),
                EdgeMs(s + 1),
                rows[s],
                slice.Select((f, i) => f.ToResult(capture.Statistics[wanted[i]])).ToList())).ToList());

        double EdgeMs(int slice) => ToMs(window.Start) + ToMs(slice * width) / count;
    }

    internal static CaptureEvents FindEvents(
        CaptureResult capture, string column, WireThresholdSide side, double threshold,
        double minDurationMs, double mergeGapMs, double startMs, double? endMs, int skip, int maxEvents,
        CancellationToken cancellationToken)
    {
        if (!double.IsFinite(threshold))
        {
            throw new InvalidOperationException("threshold must be a finite number.");
        }

        var index = ColumnIndex(capture, column);
        var window = Window.For(capture, startMs, endMs);
        var above = side == WireThresholdSide.Above;
        var limit = Math.Clamp(maxEvents, 1, MaxEvents);
        var minDuration = ToTicks(minDurationMs);
        var mergeGap = ToTicks(mergeGapMs);
        var events = new List<CaptureEvent>();
        long total = 0, totalTicks = 0, gap = 0;
        long? previous = null;
        bool? before = null;
        (long Start, long End, double Extreme, long ExtremeAt, bool CutOff)? open = null;

        void Close()
        {
            if (open is not { } done || done.End - done.Start < minDuration)
            {
                return;
            }

            if (total++ >= skip && events.Count < limit)
            {
                events.Add(new CaptureEvent(
                    ToMs(done.Start), ToMs(done.End), ToMs(done.End - done.Start), done.Extreme, ToMs(done.ExtremeAt), done.CutOff));
            }

            totalTicks += done.End - done.Start;
        }

        ReadRows(capture, window, cancellationToken, (at, values) =>
        {
            // A row without this channel says nothing about it: it neither ends an event nor extends one.
            if (values[index] is not { } value)
            {
                return;
            }

            gap = Math.Max(gap, at - previous ?? 0);
            previous = at;
            var inside = above ? value > threshold : value < threshold;
            if (inside)
            {
                if (open is { } current && (before == true || at - current.End <= mergeGap))
                {
                    var worse = above ? value > current.Extreme : value < current.Extreme;
                    open = (current.Start, at, worse ? value : current.Extreme, worse ? at : current.ExtremeAt, current.CutOff);
                }
                else
                {
                    Close();

                    // Nothing before it in the window, so where it began is not known.
                    open = (at, at, value, at, CutOff: before is null);
                }
            }

            before = inside;
        });

        if (open is { } last)
        {
            open = last with { CutOff = last.CutOff || before == true };
            Close();
        }

        return new CaptureEvents(
            capture.CaptureId!, column, capture.Statistics[index].Unit, side, threshold,
            ToMs(minDuration), ToMs(mergeGap), ToMs(window.Start), ToMs(window.End),
            ToMs(gap), total, ToMs(totalTicks), events);
    }

    internal static double ToMs(long ticks) => ticks / (double)TimeSpan.TicksPerMillisecond;

    /// <summary>To the nearest tick. Negative counts as none, and more than any capture lasts as that much.</summary>
    internal static long ToTicks(double ms) =>
        (long)Math.Round(Math.Clamp(ms, 0, TimeSpan.FromDays(3650).TotalMilliseconds) * TimeSpan.TicksPerMillisecond);

    internal static int ColumnIndex(CaptureResult capture, string column)
    {
        for (var i = 0; i < capture.Columns.Count; i++)
        {
            if (string.Equals(capture.Columns[i], column, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        throw new InvalidOperationException(
            $"Capture '{capture.CaptureId}' has no column '{column}'. It has: {string.Join(", ", capture.Columns)}.");
    }

    /// <summary>Reads every row in order, with its time in ticks from the first one.</summary>
    internal static void ReadAll(CaptureResult capture, CancellationToken cancellationToken, Action<long, double?[]> onRow) =>
        ReadRows(capture, new Window(0, long.MaxValue), cancellationToken, onRow);

    /// <summary>
    /// Reads the rows of <paramref name="window"/> in order, and the rest of the file for its hash.
    /// Only the rows of the window have their values parsed, which is most of the work.
    /// </summary>
    private static void ReadRows(
        CaptureResult capture, Window window, CancellationToken cancellationToken, Action<long, double?[]> onRow)
    {
        try
        {
            using var sha256 = SHA256.Create();
            using var file = new CryptoStream(File.OpenRead(capture.CsvPath!), sha256, CryptoStreamMode.Read);
            using var reader = new StreamReader(file);
            reader.ReadLine();

            var values = new double?[capture.Columns.Count];
            DateTime? first = null;
            var row = 0;
            while (reader.ReadLine() is { } line)
            {
                if (++row % 4096 == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var time = ParseTime(line);
                first ??= time;
                var at = (time - first.Value).Ticks;
                if (at > window.End)
                {
                    break;
                }

                if (at >= window.Start)
                {
                    ParseValues(line, values);
                    onRow(at, values);
                }
            }

            file.CopyTo(Stream.Null);
            if (Convert.ToHexStringLower(sha256.Hash!) != capture.Sha256)
            {
                throw Changed(capture);
            }
        }
        catch (FileNotFoundException)
        {
            throw new InvalidOperationException($"The file of capture '{capture.CaptureId}' is gone: {capture.CsvPath}.");
        }
        catch (Exception ex) when (ex is FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            // This server wrote every row, so one it cannot read is somebody else's.
            throw Changed(capture);
        }
    }

    private static InvalidOperationException Changed(CaptureResult capture) => new(
        $"The file of capture '{capture.CaptureId}' is not the one this server wrote (its SHA-256 differs), "
        + $"so it is not used: {capture.CsvPath}. Capture again.");

    /// <summary>
    /// The time of a row, without its UTC offset. The rows count up in local time; with the offset, the
    /// night the clocks change would put an hour into them that the capture did not have.
    /// </summary>
    private static DateTime ParseTime(ReadOnlySpan<char> line)
    {
        const string format = "yyyy-MM-ddTHH:mm:ss.fffffff";
        return DateTime.ParseExact(line[..format.Length], format, CultureInfo.InvariantCulture, DateTimeStyles.None);
    }

    private static void ParseValues(ReadOnlySpan<char> line, double?[] values)
    {
        var cell = 0;
        foreach (var range in line.Split(','))
        {
            if (cell >= LeadingCells)
            {
                var text = line[range];
                values[cell - LeadingCells] = text.IsEmpty ? null : double.Parse(text, CultureInfo.InvariantCulture);
            }

            cell++;
        }

        if (cell != values.Length + LeadingCells)
        {
            throw new FormatException();
        }
    }

    /// <summary>A part of a capture in ticks, both ends included.</summary>
    private readonly record struct Window(long Start, long End)
    {
        internal static Window For(CaptureResult capture, double startMs, double? endMs)
        {
            var start = Math.Max(0, startMs);
            var end = Math.Min(endMs ?? capture.RowSpanMs, capture.RowSpanMs);

            // Written this way round so that NaN is refused too.
            return start <= end
                ? new Window(ToTicks(start), ToTicks(end))
                : throw new InvalidOperationException(
                    $"No such window: capture '{capture.CaptureId}' runs from 0 to {capture.RowSpanMs} ms, and startMs must not be after endMs.");
        }
    }
}
