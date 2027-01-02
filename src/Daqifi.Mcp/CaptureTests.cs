namespace Daqifi.Mcp;

/// <summary>
/// Checks a kept capture against limits: pass, fail, or incomplete when not all of it could be checked.
/// </summary>
/// <remarks>
/// The rules are those of the test reports in the DAQiFi app, so the same data gets the same verdict:
/// one sample past a limit is a fail, a value equal to a limit is not past it, and a channel that could
/// not be checked is never a pass. A limit that makes no sense is refused instead, because the caller
/// can correct it at once.
/// </remarks>
internal static class CaptureTests
{
    /// <summary>Most limits in one test.</summary>
    internal const int MaxLimits = 50;

    internal static CaptureTestResult Run(
        StoredCapture stored, CaptureResult capture, string name, IReadOnlyList<CaptureLimit> limits,
        string? conditions, bool withDeviceId, CancellationToken cancellationToken)
    {
        var (result, plots) = Check(stored, capture, name, limits, cancellationToken);
        var path = Path.Combine(
            Path.GetTempPath(), $"daqifi_{capture.CaptureId}_test-{Guid.NewGuid().ToString("N")[..8]}.html");
        try
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            using var writer = new StreamWriter(file);
            writer.Write(CaptureTestReport.Html(result, capture, plots, conditions, withDeviceId, DateTimeOffset.Now));
            return result with { ReportPath = path };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The check itself is done, and its verdict stands.
            return result with { ReportError = ex.Message };
        }
    }

    private static (CaptureTestResult Result, IReadOnlyList<SignalPlot> Plots) Check(
        StoredCapture stored, CaptureResult capture, string name, IReadOnlyList<CaptureLimit> limits,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidOperationException("Give the test a name. It is the title of the report.");
        }

        if (limits is not { Count: > 0 and <= MaxLimits })
        {
            throw new InvalidOperationException($"A test needs 1 to {MaxLimits} limits.");
        }

        var problem = stored.State == WireCaptureState.Failed
            ? $"The capture failed: {stored.Error ?? capture.Warning}"
            : capture.Warning;
        var checks = limits.Select(l => new LimitCheck(capture, l, problem)).ToList();
        var plots = checks.Select(c => c.Index).Distinct().Select(i => new SignalPlot(capture, i)).ToList();
        CaptureQueries.ReadAll(capture, cancellationToken, (at, values) =>
        {
            foreach (var check in checks)
            {
                check.Add(at, values);
            }

            foreach (var plot in plots)
            {
                plot.Add(at, values);
            }
        });

        var results = checks.Select(c => c.ToResult()).ToList();
        var verdict = results.Any(r => r.Verdict == WireTestVerdict.Fail) ? WireTestVerdict.Fail
            : problem is not null || results.Any(r => r.Verdict != WireTestVerdict.Pass) ? WireTestVerdict.Incomplete
            : WireTestVerdict.Pass;

        return (new CaptureTestResult(
            name, capture.CaptureId!, capture.Sha256!, verdict, Warnings(stored, capture, problem), results,
            ReportPath: null, ReportError: null), plots);
    }

    /// <summary>What a reader has to know beside the verdict.</summary>
    private static List<string> Warnings(StoredCapture stored, CaptureResult capture, string? problem)
    {
        var warnings = new List<string>();
        if (problem is not null)
        {
            warnings.Add(problem);
        }

        if (stored.State == WireCaptureState.Stopped)
        {
            warnings.Add(FormattableString.Invariant(
                $"The capture was stopped early, so the test covers {capture.RowSpanMs:0.###} ms."));
        }

        if (capture.DroppedSampleCount > 0)
        {
            warnings.Add(FormattableString.Invariant(
                $"This computer dropped {capture.DroppedSampleCount} samples during the capture. They were not checked."));
        }

        return warnings;
    }

    /// <summary>One limit, fed every row of the capture in order.</summary>
    private sealed class LimitCheck
    {
        private readonly CaptureLimit _limit;
        private readonly ChannelStatistics _channel;
        private readonly RunningStatistics _figures = new();
        private readonly long _start;
        private readonly long _end;
        private readonly double _startMs;
        private readonly double _endMs;
        private readonly string? _problem;
        private readonly bool _isUncertain;
        private long? _previous;
        private long _gap;
        private int _side;
        private long _pastSince;
        private long _pastTicks;
        private long _pastCount;
        private long _pastSampleCount;
        private double? _firstPastAtMs;

        /// <param name="captureProblem">Why the capture has less than it should, or null.</param>
        internal LimitCheck(CaptureResult capture, CaptureLimit limit, string? captureProblem)
        {
            _limit = limit;
            Index = CaptureQueries.ColumnIndex(capture, limit.Column);
            _channel = capture.Statistics[Index];
            var column = _channel.Column;

            if (limit is { Low: null, High: null })
            {
                throw new InvalidOperationException($"The limit for {column} needs a low or a high value.");
            }

            if (new[] { limit.Low, limit.High, limit.StartMs, limit.EndMs }.Any(v => v is { } value && !double.IsFinite(value)))
            {
                throw new InvalidOperationException($"The values of the limit for {column} must be finite numbers.");
            }

            if (limit.Low > limit.High)
            {
                throw new InvalidOperationException($"The limit for {column} has its low value above its high one.");
            }

            if (limit.Unit is { } unit && unit != _channel.Unit)
            {
                throw new InvalidOperationException(
                    $"The limit for {column} is in {unit}, and the capture has it in {_channel.Unit ?? "0 and 1, with no unit"}. "
                    + "Convert the limit, or set the unit with label_analog_channel and capture again.");
            }

            if (limit.Figure == WireTestFigure.StandardDeviation && _channel.Unit is null)
            {
                throw new InvalidOperationException($"{column} is digital, so it has no standard deviation.");
            }

            if (limit.StartMs < 0 || limit.EndMs < 0)
            {
                throw new InvalidOperationException(
                    $"The limit for {column} is about a time before the capture. Times count from its first row, so 0 is the earliest.");
            }

            _isUncertain = capture.ChannelsAreUncertain;
            _startMs = limit.StartMs ?? 0;
            _endMs = limit.EndMs ?? capture.RowSpanMs;
            if (_startMs > _endMs && limit.EndMs is not null)
            {
                throw new InvalidOperationException($"The limit for {column} ends before it starts.");
            }

            _start = CaptureQueries.ToTicks(_startMs);
            _end = CaptureQueries.ToTicks(_endMs);

            // Asked about a time that the capture does not have, so it cannot pass.
            if (_startMs > capture.RowSpanMs || _endMs > capture.RowSpanMs)
            {
                _problem = FormattableString.Invariant(
                    $"The limit is for {_startMs:0.###} to {Math.Max(_startMs, _endMs):0.###} ms, and the capture ends at {capture.RowSpanMs:0.###} ms.");
            }
            else if (limit.EndMs is null || _isUncertain)
            {
                // To the end of a capture that did not get to its end, or about an input that may be another one.
                _problem = captureProblem;
            }
        }

        /// <summary>The place of the channel in a row.</summary>
        internal int Index { get; }

        internal void Add(long at, double?[] values)
        {
            if (at < _start || at > _end || values[Index] is not { } value)
            {
                return;
            }

            _gap = Math.Max(_gap, at - _previous ?? 0);
            _figures.Add(value, CaptureQueries.ToMs(at));
            if (_limit.Figure == WireTestFigure.EverySample)
            {
                var side = value > _limit.High ? 1 : value < _limit.Low ? -1 : 0;
                if (side != _side)
                {
                    ClosePast();
                    if (side != 0)
                    {
                        _pastCount++;
                        _pastSince = at;
                        _firstPastAtMs ??= CaptureQueries.ToMs(at);
                    }
                }

                _side = side;
                _pastSampleCount += side == 0 ? 0 : 1;
            }

            _previous = at;
        }

        private void ClosePast()
        {
            if (_side != 0)
            {
                _pastTicks += _previous!.Value - _pastSince;
            }
        }

        internal CaptureLimitResult ToResult()
        {
            ClosePast();
            _side = 0;
            var figures = _figures.ToResult(_channel);
            double? measured = _limit.Figure switch
            {
                WireTestFigure.Mean => figures.Mean,
                WireTestFigure.PeakToPeak => figures.Maximum - figures.Minimum,
                WireTestFigure.StandardDeviation => figures.StandardDeviation,
                _ => null,
            };
            // A value that is not a number leaves no time in the file, so it counts against every
            // limit of its channel, also against one about another part of the capture.
            var problem = _problem
                ?? (figures.SampleCount == 0 ? "This channel has no samples in that time."
                    : _channel.NonFiniteSampleCount > 0
                        ? FormattableString.Invariant($"{_channel.NonFiniteSampleCount} samples of this capture are not a number, so they could not be checked.")
                    : _limit.Figure != WireTestFigure.EverySample && measured is null ? "There are too few samples for this figure."
                    : null);

            // Data that is missing cannot undo a sample past the limit, and it can only make the
            // peak-to-peak larger. It can move the mean and the standard deviation either way.
            // It says nothing when the samples may be those of another input.
            var isPast = !_isUncertain && _limit.Figure switch
            {
                WireTestFigure.EverySample => _pastCount > 0,
                WireTestFigure.PeakToPeak => measured > _limit.High || (problem is null && measured < _limit.Low),
                _ => problem is null && (measured > _limit.High || measured < _limit.Low),
            };

            return new CaptureLimitResult(
                figures.Column, figures.Name, figures.Unit, _limit.Figure, _limit.Low, _limit.High, _startMs, _endMs,
                isPast ? WireTestVerdict.Fail : problem is null ? WireTestVerdict.Pass : WireTestVerdict.Incomplete,
                problem, measured, _firstPastAtMs, _pastCount, _pastSampleCount, CaptureQueries.ToMs(_pastTicks), CaptureQueries.ToMs(_gap),
                figures);
        }
    }
}

/// <summary>
/// The lowest and the highest value of a signal in each narrow part of a capture, which is all that a
/// picture of it can show: a single sample past a limit stays visible, however long the capture is.
/// </summary>
internal sealed class SignalPlot(CaptureResult capture, int index)
{
    internal const int Parts = 640;

    private readonly long _length = Math.Max(1, CaptureQueries.ToTicks(capture.RowSpanMs));

    internal string Column { get; } = capture.Columns[index];

    /// <summary>One for each part, or null where the channel has no sample.</summary>
    internal (double Low, double High)?[] Values { get; } = new (double, double)?[Parts];

    internal void Add(long at, double?[] values)
    {
        if (values[index] is not { } value || !double.IsFinite(value))
        {
            return;
        }

        var part = (int)Math.Min(at * Parts / _length, Parts - 1);
        Values[part] = Values[part] is { } so ? (Math.Min(so.Low, value), Math.Max(so.High, value)) : (value, value);
    }
}
