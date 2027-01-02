using System.Globalization;
using System.Net;
using System.Text;

namespace Daqifi.Mcp;

/// <summary>
/// The report of a test as one HTML file: it opens in any browser, needs no network, and prints to PDF.
/// </summary>
/// <remarks>
/// It has no script, and every text in it goes through <see cref="Text"/>: names, units and conditions
/// come from a caller. A report is often sent to others, so it names the device, whose id has the serial
/// number, only on request, and the data file without its folder. Numbers are written the same on every machine, because a report is passed on.
/// </remarks>
internal static class CaptureTestReport
{
    private const int Width = 720;
    private const int Height = 200;
    private const int Left = 64;
    private const int Right = 12;
    private const int Top = 12;
    private const int Bottom = 28;

    internal static string Html(
        CaptureTestResult test, CaptureResult capture, IReadOnlyList<SignalPlot> plots, string? conditions,
        bool withDeviceId, DateTimeOffset now)
    {
        var html = new StringBuilder();
        var (word, color, meaning) = test.Verdict switch
        {
            WireTestVerdict.Pass => ("PASS", "#0a6b0a", "Every signal stayed within its limits."),
            WireTestVerdict.Fail => ("FAIL", "#b3261e", "At least one signal went outside its limits."),
            _ => ("INCOMPLETE", "#8a5a00", "Not all of it could be checked, so this is not a pass."),
        };

        html.Append(CultureInfo.InvariantCulture, $$"""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width">
            <title>{{Text(test.Name)}}: {{word}}</title>
            <style>
            body { font: 14px/1.5 system-ui, sans-serif; color: #1f1f1f; background: #fff; max-width: 760px; margin: 32px auto; padding: 0 20px }
            h1 { font-size: 24px; line-height: 1.25; margin: 0 0 12px } h2 { font-size: 16px; margin: 28px 0 8px }
            .verdict { color: #fff; background: {{color}}; border-radius: 6px; padding: 12px 16px; print-color-adjust: exact; -webkit-print-color-adjust: exact }
            .verdict b { font-size: 20px; margin-right: 10px }
            .wide { overflow-x: auto } table { border-collapse: collapse; width: 100% }
            th, td { text-align: left; vertical-align: top; padding: 6px 12px 6px 0; border-bottom: 1px solid #ddd; overflow-wrap: break-word }
            th { font-weight: 600 } td b { white-space: nowrap } dt { color: #5c5c5c } dd { margin: 0 0 6px; overflow-wrap: anywhere }
            .note { color: #5c5c5c } .text { white-space: pre-wrap } svg { width: 100%; height: auto } figure { margin: 0 0 16px; break-inside: avoid }
            </style></head><body>
            <h1>{{Text(test.Name)}}</h1>
            <div class="verdict"><b>{{word}}</b>{{meaning}}</div>

            """);

        foreach (var warning in test.Warnings)
        {
            html.Append(CultureInfo.InvariantCulture, $"<p><b>Note:</b> {Text(warning)}</p>\n");
        }

        if (!string.IsNullOrWhiteSpace(conditions))
        {
            html.Append(CultureInfo.InvariantCulture, $"<h2>Test conditions</h2>\n<p class=\"text\">{Text(conditions)}</p>\n");
        }

        html.Append("<h2>Limits</h2>\n<div class=\"wide\"><table><tr><th>Signal</th><th>Limit</th><th>Measured</th><th>Result</th></tr>\n");
        foreach (var limit in test.Limits)
        {
            html.Append(
                CultureInfo.InvariantCulture,
                $"<tr><td>{Text(SignalName(limit))}</td><td>{Text(LimitText(limit))}</td><td>{Text(MeasuredText(limit))}</td><td><b>{Word(limit.Verdict)}</b>{(limit.Problem is { } problem ? $"<br>{Text(problem)}" : "")}</td></tr>\n");
        }

        html.Append("</table></div>\n<h2>Signals</h2>\n");
        foreach (var plot in plots)
        {
            AppendPlot(html, plot, capture, [.. test.Limits.Where(l => l.Column == plot.Column)]);
        }

        html.Append(CultureInfo.InvariantCulture, $"""
            <p class="note">The lines show the lowest and highest value in each part of the capture. The verdict uses every sample.</p>
            <h2>Data</h2>
            <dl>
            <dt>Report written</dt><dd>{now:yyyy-MM-dd HH:mm:ss zzz}</dd>
            {(withDeviceId ? $"<dt>Device</dt><dd>{Text(capture.DeviceId)}</dd>" : "")}
            <dt>Capture</dt><dd>{Text(test.CaptureId)}: {Number(capture.RowSpanMs)} ms, {capture.RowCount} rows, {Rate(capture)}</dd>
            <dt>File</dt><dd>{Text(Path.GetFileName(capture.CsvPath))}</dd>
            <dt>SHA-256 of the file</dt><dd>{Text(test.Sha256)}</dd>
            <dt>Written by</dt><dd>{Text($"{ServerVersion.PackageId} {ServerVersion.Current}")}</dd>
            </dl>
            </body></html>

            """);
        return html.ToString();
    }

    /// <summary>
    /// A number with six digits, or with all of them when six would show it as equal to a limit that it
    /// is not equal to: "5 V" beside FAIL, for a limit of 5 V, would look wrong.
    /// </summary>
    internal static string Number(double value, params double?[] limits)
    {
        var text = value.ToString("G6", CultureInfo.InvariantCulture);
        return limits.Any(l => l is { } limit && limit != value && limit.ToString("G6", CultureInfo.InvariantCulture) == text)
            ? value.ToString("R", CultureInfo.InvariantCulture)
            : text;
    }

    private static string SignalName(CaptureLimitResult limit) =>
        limit.Name is { } name ? $"{name} ({limit.Column})" : limit.Column;

    private static string LimitText(CaptureLimitResult limit)
    {
        var figure = limit.Figure switch
        {
            WireTestFigure.Mean => "Mean",
            WireTestFigure.PeakToPeak => "Peak-to-peak",
            WireTestFigure.StandardDeviation => "Standard deviation",
            _ => "Every sample",
        };
        var range = (limit.Low, limit.High) switch
        {
            ({ } low, { } high) => $"{Exact(low)} to {Exact(high)}",
            ({ } low, null) => $"at least {Exact(low)}",
            (_, { } high) => $"at most {Exact(high)}",
            _ => "",
        };
        return $"{figure} {range}{Unit(limit)}, from {Number(limit.StartMs)} to {Number(limit.EndMs)} ms";
    }

    private static string MeasuredText(CaptureLimitResult limit)
    {
        var figures = limit.Statistics;
        if (limit.Figure != WireTestFigure.EverySample)
        {
            return limit.Measured is { } measured ? $"{Number(measured, limit.Low, limit.High)}{Unit(limit)}" : "–";
        }

        if (figures is not { Minimum: { } minimum, Maximum: { } maximum })
        {
            return "–";
        }

        // The duration is not in the report: a time of one sample counts as 0 ms there, so a signal
        // that jumps past the limit at every other sample would look fine.
        var text = $"{Number(minimum, limit.Low, limit.High)} to {Number(maximum, limit.Low, limit.High)}{Unit(limit)}, ";
        return limit.FirstPastAtMs is { } first
            ? $"{text}{limit.PastSampleCount} of {figures.SampleCount} samples past the limit, first at {Number(first)} ms"
            : $"{text}{figures.SampleCount} samples";
    }

    private static void AppendPlot(
        StringBuilder html, SignalPlot plot, CaptureResult capture, IReadOnlyList<CaptureLimitResult> limits)
    {
        var levels = limits.Where(l => l.Figure is WireTestFigure.EverySample or WireTestFigure.Mean)
            .SelectMany(l => new[] { l.Low, l.High }).OfType<double>().Distinct().ToList();
        var title = SignalName(limits[0]) + (limits[0].Unit is { } unit ? $", {unit}" : "");
        var shown = plot.Values.OfType<(double Low, double High)>().ToList();
        if (shown.Count == 0)
        {
            html.Append(CultureInfo.InvariantCulture, $"<p>{Text(title)}: no samples.</p>\n");
            return;
        }

        var bottom = Math.Min(shown.Min(v => v.Low), levels.DefaultIfEmpty(double.PositiveInfinity).Min());
        var top = Math.Max(shown.Max(v => v.High), levels.DefaultIfEmpty(double.NegativeInfinity).Max());

        // In quarters: the difference of two very large numbers can be infinite.
        var margin = Math.Max((top / 4 - bottom / 4) * 0.08, Math.Max(Math.Abs(top), Math.Abs(bottom)) / 4 * 1e-9);
        margin = margin > 0 ? margin : 1;
        var (lowest, highest) = (bottom / 4 - margin, top / 4 + margin);

        html.Append(CultureInfo.InvariantCulture, $"<figure><figcaption>{Text(title)}</figcaption>\n<svg viewBox=\"0 0 {Width} {Height}\" role=\"img\" aria-label=\"{Text(title)} over time\" font-size=\"11\" fill=\"#5c5c5c\">\n");
        foreach (var value in new[] { bottom, top }.Distinct())
        {
            html.Append(CultureInfo.InvariantCulture, $"<line x1=\"{Left}\" x2=\"{Width - Right}\" y1=\"{Y(value):0.##}\" y2=\"{Y(value):0.##}\" stroke=\"#e4e4e4\"/><text x=\"{Left - 6}\" y=\"{Y(value) + 4:0.##}\" text-anchor=\"end\">{value.ToString("G4", CultureInfo.InvariantCulture)}</text>\n");
        }

        // A break in the line where parts have no samples, unless the capture has fewer rows than parts.
        var path = new StringBuilder();
        var mostEmpty = Math.Max(1, (int)Math.Ceiling(2.0 * SignalPlot.Parts / Math.Max(1, capture.RowCount)));
        int? last = null;
        for (var i = 0; i < plot.Values.Length; i++)
        {
            if (plot.Values[i] is not { } value)
            {
                continue;
            }

            var x = Left + (i + 0.5) * (Width - Left - Right) / SignalPlot.Parts;
            path.Append(CultureInfo.InvariantCulture, $"{(last is { } l && i - l <= mostEmpty ? 'L' : 'M')}{x:0.##} {Y(value.Low):0.##}L{x:0.##} {Y(value.High):0.##}");
            last = i;
        }

        html.Append(CultureInfo.InvariantCulture, $"<path d=\"{path}\" fill=\"none\" stroke=\"#2a78d6\" stroke-width=\"1.5\" stroke-linejoin=\"round\" stroke-linecap=\"round\"/>\n");
        foreach (var level in levels)
        {
            html.Append(CultureInfo.InvariantCulture, $"<line x1=\"{Left}\" x2=\"{Width - Right}\" y1=\"{Y(level):0.##}\" y2=\"{Y(level):0.##}\" stroke=\"#b3261e\" stroke-dasharray=\"6 4\"/><text x=\"{Width - Right}\" y=\"{Y(level) - 4:0.##}\" text-anchor=\"end\" fill=\"#1f1f1f\" stroke=\"#fff\" stroke-width=\"3\" paint-order=\"stroke\">limit {Exact(level)}</text>\n");
        }

        html.Append(CultureInfo.InvariantCulture, $"<text x=\"{Left}\" y=\"{Height - 8}\">0 ms</text><text x=\"{Width - Right}\" y=\"{Height - 8}\" text-anchor=\"end\">{Number(capture.RowSpanMs)} ms</text>\n</svg></figure>\n");

        double Y(double value) => Top + (highest - value / 4) / (highest - lowest) * (Height - Top - Bottom);
    }

    private static string Word(WireTestVerdict verdict) => verdict switch
    {
        WireTestVerdict.Pass => "Pass",
        WireTestVerdict.Fail => "Fail",
        _ => "Incomplete",
    };

    /// <summary>A limit as the caller gave it.</summary>
    private static string Exact(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static string Unit(CaptureLimitResult limit) => limit.Unit is { } unit ? $" {unit}" : "";

    /// <summary>A recording from the SD card does not tell the rate it was set to, so its rows do.</summary>
    private static string Rate(CaptureResult capture) => capture.SampleRateHz > 0
        ? $"set to {capture.SampleRateHz} Hz"
        : $"{Number(capture.DeviceClockRateHz)} rows per second";

    private static string Text(string? text) => WebUtility.HtmlEncode(text ?? "");
}
