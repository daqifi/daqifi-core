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
/// milliseconds from the first row, by the device's clock.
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
        var width = (window.EndMs - window.StartMs) / count;
        var rows = new long[count];
        var figures = Enumerable.Range(0, count)
            .Select(_ => wanted.Select(_ => new RunningStatistics()).ToArray())
            .ToArray();

        double? previousMs = null;
        var gapMs = 0.0;
        ReadRows(capture, window, cancellationToken, (atMs, values) =>
        {
            gapMs = Math.Max(gapMs, atMs - previousMs ?? 0);
            previousMs = atMs;
            var slice = width > 0 ? Math.Min((int)((atMs - window.StartMs) / width), count - 1) : 0;
            rows[slice]++;
            for (var i = 0; i < wanted.Count; i++)
            {
                if (values[wanted[i]] is { } value)
                {
                    figures[slice][i].Add(value, atMs);
                }
            }
        });

        return new CaptureMeasurement(
            capture.CaptureId!,
            window.StartMs,
            window.EndMs,
            rows.Sum(),
            gapMs,
            figures.Select((slice, s) => new CaptureSlice(
                window.StartMs + s * width,
                window.StartMs + (s + 1) * width,
                rows[s],
                slice.Select((f, i) => f.ToResult(capture.Statistics[wanted[i]])).ToList())).ToList());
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
        var events = new List<CaptureEvent>();
        long total = 0;
        var totalMs = 0.0;
        CaptureEvent? open = null;
        bool? before = null;
        double? previousMs = null;
        var gapMs = 0.0;

        void Close(CaptureEvent done)
        {
            if (done.DurationMs < minDurationMs)
            {
                return;
            }

            if (total++ >= skip && events.Count < limit)
            {
                events.Add(done);
            }

            totalMs += done.DurationMs;
        }

        ReadRows(capture, window, cancellationToken, (atMs, values) =>
        {
            // A row without this channel says nothing about it: it neither ends an event nor extends one.
            if (values[index] is not { } value)
            {
                return;
            }

            gapMs = Math.Max(gapMs, atMs - previousMs ?? 0);
            previousMs = atMs;
            var inside = above ? value > threshold : value < threshold;
            if (inside)
            {
                if (open is { } current && (before == true || atMs - current.EndMs <= mergeGapMs))
                {
                    var worse = above ? value > current.Extreme : value < current.Extreme;
                    open = current with
                    {
                        EndMs = atMs,
                        DurationMs = atMs - current.StartMs,
                        Extreme = worse ? value : current.Extreme,
                        ExtremeAtMs = worse ? atMs : current.ExtremeAtMs,
                    };
                }
                else
                {
                    if (open is { } previous)
                    {
                        Close(previous);
                    }

                    // Nothing before it in the window, so where it began is not known.
                    open = new CaptureEvent(atMs, atMs, 0, value, atMs, CutOff: before is null);
                }
            }

            before = inside;
        });

        if (open is { } last)
        {
            Close(last with { CutOff = last.CutOff || before == true });
        }

        return new CaptureEvents(
            capture.CaptureId!, column, capture.Statistics[index].Unit, side, threshold,
            Math.Max(0, minDurationMs), Math.Max(0, mergeGapMs), window.StartMs, window.EndMs,
            gapMs, total, totalMs, events);
    }

    private static int ColumnIndex(CaptureResult capture, string column)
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

    /// <summary>
    /// Reads the rows of <paramref name="window"/> in order, and the rest of the file for its hash.
    /// Only the rows of the window have their values parsed, which is most of the work.
    /// </summary>
    private static void ReadRows(
        CaptureResult capture, Window window, CancellationToken cancellationToken, Action<double, double?[]> onRow)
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
                var atMs = (time - first.Value).TotalMilliseconds;
                if (atMs > window.EndMs)
                {
                    break;
                }

                if (atMs >= window.StartMs)
                {
                    ParseValues(line, values);
                    onRow(atMs, values);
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

    /// <summary>A part of a capture, both ends included.</summary>
    private readonly record struct Window(double StartMs, double EndMs)
    {
        internal static Window For(CaptureResult capture, double startMs, double? endMs)
        {
            var start = Math.Max(0, startMs);
            var end = Math.Min(endMs ?? capture.RowSpanMs, capture.RowSpanMs);

            // Written this way round so that NaN is refused too.
            return start <= end
                ? new Window(start, end)
                : throw new InvalidOperationException(
                    $"No such window: capture '{capture.CaptureId}' runs from 0 to {capture.RowSpanMs} ms, and startMs must not be after endMs.");
        }
    }
}
