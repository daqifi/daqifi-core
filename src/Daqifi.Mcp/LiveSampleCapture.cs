using System.Diagnostics;
using Daqifi.Core.Channel;
using Daqifi.Core.Export;

namespace Daqifi.Mcp;

/// <summary>
/// Identifies a channel within a capture: type <b>and</b> number. The number alone is ambiguous —
/// a device numbers its analog inputs and its digital pins from 0 independently, so AI0 and DIO0
/// are different channels with the same number.
/// </summary>
internal readonly record struct ChannelKey(ChannelType Type, int Number)
{
    internal static ChannelKey For(IChannel channel) => new(channel.Type, channel.ChannelNumber);

    /// <summary>
    /// The column label an agent sees. <c>AI0</c>/<c>DIO0</c> rather than Core's "Analog Channel 0",
    /// matching the naming the SD-card CSV export already uses for analog columns.
    /// </summary>
    internal string Label => Type == ChannelType.Digital ? $"DIO{Number}" : $"AI{Number}";
}

/// <summary>What a channel was called and measured in while a capture ran.</summary>
internal readonly record struct ChannelLabel(string? Name, string? Unit)
{
    internal static ChannelLabel For(IChannel channel) => new(
        channel.Name == channel.PhysicalName ? null : channel.Name,
        channel is IScaledChannel scaled ? scaled.Unit ?? SampleValueUnits.Volts : null);
}

/// <summary>
/// Where a capture puts the samples it reads. Two implementations, one per tool: the latest value
/// per channel (<see cref="LatestValueSink"/>) and timestamp-aligned rows (<see cref="SampleRowSink"/>).
/// </summary>
internal interface ILiveSampleSink
{
    /// <summary>Files one sample.</summary>
    /// <returns><c>false</c> when this sink has all it can hold and the capture should stop.</returns>
    bool Add(LiveSample sample);

    /// <summary>Whether the sink has everything it was asked for, so the capture can stop early.</summary>
    bool IsComplete { get; }

    /// <summary>
    /// Samples that arrived for a channel outside the set the capture was built for — a channel
    /// enabled by another caller after the capture started. Reported rather than silently dropped.
    /// </summary>
    long UnexpectedSampleCount { get; }
}

/// <summary>What a capture run did, as opposed to what it collected (which the sink holds).</summary>
/// <param name="SampleCount">Samples read off the live stream, including any the sink did not want.</param>
/// <param name="Elapsed">Wall-clock time the capture actually ran for.</param>
/// <param name="DataElapsed">
/// Wall-clock time between the first sample and the last — <see cref="Elapsed"/> without the wait
/// for the device to get going, which is 85-110 ms when the capture had to start the stream itself.
/// This is what a measured rate has to be divided by; dividing by <see cref="Elapsed"/> would
/// under-report the device by that wait, which on a short capture is most of it. Zero when fewer
/// than two samples arrived.
/// </param>
/// <param name="LongestSilence">The longest wait for the next sample, also at the start and the end.</param>
/// <param name="SilenceAtEnd">Time from the last sample to the end, or the whole time when none arrived.</param>
/// <param name="StreamEnded">Whether the stream ended by itself, as it does when the device is disconnected.</param>
internal readonly record struct LiveCaptureOutcome(
    long SampleCount,
    TimeSpan Elapsed,
    TimeSpan DataElapsed,
    TimeSpan LongestSilence,
    TimeSpan SilenceAtEnd,
    bool StreamEnded = false);

/// <summary>
/// Drives the device's live sample stream into a sink for a bounded window — the shared engine
/// behind <c>read_channel_values</c> and <c>capture_samples</c> (#498).
/// </summary>
internal static class LiveSampleCapture
{
    /// <summary>
    /// Reads samples into <paramref name="sink"/> until it is complete, the window elapses, or the
    /// stream ends.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <paramref name="onSubscribed"/> is where the caller starts the device's stream, and it runs
    /// where it does on purpose. Core's live stream subscribes to the channels' sample events in
    /// the part of its iterator body that runs <i>synchronously</i>, before the first await — so the
    /// subscription is in place once <c>MoveNextAsync</c> has returned, whether or not it has
    /// completed. Starting the device stream at that point rather than before the enumeration is
    /// what keeps the first samples of a capture from being decoded while nothing is listening.
    /// </para>
    /// <para>
    /// The window ending is not a failure: it is how a timed capture finishes, so the cancellation
    /// it raises is swallowed here. The caller's own <paramref name="cancellationToken"/> is not —
    /// that propagates, as does a <c>DeviceNotConnectedException</c> from an unplug mid-capture,
    /// because a capture cut short must not be indistinguishable from a complete one.
    /// </para>
    /// </remarks>
    /// <param name="samples">The device's live sample stream.</param>
    /// <param name="sink">Where samples are filed.</param>
    /// <param name="window">How long to read for.</param>
    /// <param name="onSubscribed">Run once the enumeration is subscribed; null when nothing is needed.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <param name="onSamplingEnded">
    /// Run once, at the moment no further sample will be taken: when the sink has all it wants,
    /// when the window or the caller's token fires (as it fires, not when the read notices), or
    /// when the stream ends or fails. Whenever it is the capture that stops, this runs
    /// <b>before</b> the enumeration is torn down, which can take a while — it is for whatever
    /// must not act on a capture that is already over. (A stream that ends or fails by itself has
    /// torn itself down already; this still runs, just not first.) May run on a timer thread, so
    /// it has to be quick and must not throw.
    /// </param>
    /// <param name="endEarly">
    /// Ends the window when it fires. Unlike <paramref name="cancellationToken"/> that is no failure:
    /// the capture keeps what it has.
    /// </param>
    internal static async Task<LiveCaptureOutcome> DrainAsync(
        IAsyncEnumerable<LiveSample> samples,
        ILiveSampleSink sink,
        TimeSpan window,
        Action? onSubscribed,
        CancellationToken cancellationToken,
        Action? onSamplingEnded = null,
        CancellationToken endEarly = default)
    {
        var stopwatch = Stopwatch.StartNew();

        // What ends the read. Deliberately not linked to the caller's token or given a timeout of
        // its own: it is cancelled only through Stop below, so sampling is always said to have
        // ended before the stream can see the cancel. Registering for that on a linked source
        // would not do — a source runs its callbacks newest first, and the stream registers its
        // own on every read, so it would hear about the cancel ahead of the listener.
        using var windowCts = new CancellationTokenSource();
        using var windowTimer = new CancellationTokenSource(window);

        var ended = 0;
        void SamplingEnded()
        {
            if (onSamplingEnded is not null && Interlocked.Exchange(ref ended, 1) == 0)
            {
                onSamplingEnded();
            }
        }

        void Stop()
        {
            SamplingEnded();
            windowCts.Cancel();
        }

        long sampleCount = 0;
        TimeSpan firstSampleAt = TimeSpan.Zero;
        TimeSpan lastSampleAt = TimeSpan.Zero;
        var streamEnded = true;
        TimeSpan longestSilence = TimeSpan.Zero;

        void EndSilence(TimeSpan at)
        {
            longestSilence = at - lastSampleAt > longestSilence ? at - lastSampleAt : longestSilence;
        }

        await using var enumerator = samples.GetAsyncEnumerator(windowCts.Token);
        using var onWindowElapsed = windowTimer.Token.Register(Stop);
        using var onCallerCancelled = cancellationToken.Register(Stop);
        using var onEndEarly = endEarly.Register(Stop);

        var pending = enumerator.MoveNextAsync();

        try
        {
            onSubscribed?.Invoke();
        }
        catch
        {
            // Starting the stream failed. The read already in flight has to be ended before the
            // enumerator can be disposed — disposing an async iterator with a MoveNextAsync
            // outstanding throws NotSupportedException, which would replace the failure the caller
            // actually needs to see with a meaningless one.
            Stop();
            try
            {
                await pending.ConfigureAwait(false);
            }
            catch
            {
                // The read we just cancelled, or the same failure again. Either way the original
                // exception below is the one worth reporting.
            }

            throw;
        }

        try
        {
            while (await pending.ConfigureAwait(false))
            {
                var arrivedAt = stopwatch.Elapsed;
                EndSilence(arrivedAt);
                lastSampleAt = arrivedAt;
                if (sampleCount++ == 0)
                {
                    firstSampleAt = lastSampleAt;
                }

                if (!sink.Add(enumerator.Current) || sink.IsComplete)
                {
                    streamEnded = false;
                    break;
                }

                pending = enumerator.MoveNextAsync();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The capture window elapsed.
            streamEnded = false;
        }
        finally
        {
            // The row budget, the end of the stream, or a failure. The window and the caller's
            // token have already said so, through Stop.
            SamplingEnded();
        }

        var elapsed = stopwatch.Elapsed;
        EndSilence(elapsed);
        return new LiveCaptureOutcome(
            sampleCount, elapsed, lastSampleAt - firstSampleAt, longestSilence, elapsed - lastSampleAt, streamEnded);
    }
}

/// <summary>
/// Keeps the most recent sample per channel — what <c>read_channel_values</c> answers with. Completes
/// as soon as every expected channel has reported once, so a spot check on a healthy device returns
/// in about one sample period rather than waiting out its timeout.
/// </summary>
internal sealed class LatestValueSink : ILiveSampleSink
{
    private readonly Dictionary<ChannelKey, LiveSample> _latest = new();
    private readonly HashSet<ChannelKey> _expected;

    internal LatestValueSink(IEnumerable<ChannelKey> expected)
    {
        _expected = expected.ToHashSet();
    }

    public long UnexpectedSampleCount { get; private set; }

    public bool IsComplete => _latest.Count >= _expected.Count;

    public bool Add(LiveSample sample)
    {
        var key = ChannelKey.For(sample.Channel);
        if (!_expected.Contains(key))
        {
            UnexpectedSampleCount++;
            return true;
        }

        _latest[key] = sample;
        return true;
    }

    /// <summary>The latest sample for <paramref name="key"/>, or null when that channel never reported.</summary>
    internal IDataSample? Latest(ChannelKey key) => _latest.TryGetValue(key, out var sample) ? sample.Sample : null;

    /// <summary>How many of the expected channels have reported at least once.</summary>
    internal int ReportedChannelCount => _latest.Count;
}

/// <summary>
/// One channel's statistics over a capture, updated sample by sample (Welford's method, which stays
/// accurate where a running sum of squares would cancel out a small noise on a large offset).
/// </summary>
internal sealed class RunningStatistics
{
    private long _sampleCount;
    private long _finiteCount;
    private double _minimum = double.PositiveInfinity;
    private double _minimumAtMs;
    private double _maximum = double.NegativeInfinity;
    private double _maximumAtMs;
    private double _mean;
    private double _squaredDeviations;

    /// <param name="value">The sample.</param>
    /// <param name="atMs">When it was read, in milliseconds from the capture's first row.</param>
    internal void Add(double value, double atMs)
    {
        _sampleCount++;

        // One NaN would make every figure NaN, which JSON cannot carry either: counted, not used.
        if (!double.IsFinite(value))
        {
            return;
        }

        _finiteCount++;
        if (value < _minimum)
        {
            (_minimum, _minimumAtMs) = (value, atMs);
        }

        if (value > _maximum)
        {
            (_maximum, _maximumAtMs) = (value, atMs);
        }

        var delta = value - _mean;
        _mean += delta / _finiteCount;
        _squaredDeviations += delta * (value - _mean);
    }

    internal ChannelStatistics ToResult(ChannelKey channel, ChannelLabel label) =>
        ToResult(channel.Label, label, deviates: channel.Type != ChannelType.Digital);

    /// <summary>These figures, for the same channel as <paramref name="whole"/>.</summary>
    internal ChannelStatistics ToResult(ChannelStatistics whole) =>
        ToResult(whole.Column, new ChannelLabel(whole.Name, whole.Unit), deviates: whole.Unit is not null);

    internal ChannelStatistics ToResult(string column, ChannelLabel label, bool deviates)
    {
        var hasValues = _finiteCount > 0;

        return new ChannelStatistics(
            column,
            label.Name,
            label.Unit,
            _sampleCount,
            _sampleCount - _finiteCount,
            hasValues ? _minimum : null,
            hasValues ? _minimumAtMs : null,
            hasValues ? _maximum : null,
            hasValues ? _maximumAtMs : null,
            hasValues ? _mean : null,
            deviates && _finiteCount > 1 ? Math.Sqrt(_squaredDeviations / (_finiteCount - 1)) : null);
    }
}

/// <summary>
/// Groups samples into timestamp-aligned rows — what <c>capture_samples</c> returns. One row is one
/// device sample tick with a column per channel, the same shape as the SD-card CSV export.
/// </summary>
/// <remarks>
/// A row is closed when the timestamp changes <b>or</b> when a channel that already has a value in
/// the open row reports again. The second rule is what keeps a value from being overwritten on a
/// device whose clock hands out the same timestamp to consecutive frames — which firmware 3.7.2
/// does at high sample rates.
/// </remarks>
internal sealed class SampleRowSink : ILiveSampleSink
{
    private readonly IReadOnlyList<ChannelKey> _columns;
    private readonly Dictionary<ChannelKey, int> _columnIndex;
    private readonly int _maxRows;
    private readonly List<CaptureRow> _rows;
    private readonly Action<CaptureRow> _keep;
    private readonly RunningStatistics[] _statistics;

    private double?[]? _open;
    private DateTime? _firstTimestamp;
    private DateTime _lastRowTimestamp;
    private DateTime _openTimestamp;
    private uint? _openDeviceTimestamp;

    /// <param name="columns">The channels, in column order.</param>
    /// <param name="maxRows">How many rows end the capture.</param>
    /// <param name="keep">Takes each finished row; the sink holds them when null.</param>
    internal SampleRowSink(IReadOnlyList<ChannelKey> columns, int maxRows, Action<CaptureRow>? keep = null)
    {
        _columns = columns;
        _columnIndex = new Dictionary<ChannelKey, int>(columns.Count);
        for (var i = 0; i < columns.Count; i++)
        {
            _columnIndex[columns[i]] = i;
        }

        _maxRows = maxRows;
        _rows = new List<CaptureRow>(keep is null ? Math.Min(maxRows, 1024) : 0);
        _keep = keep ?? _rows.Add;
        _statistics = columns.Select(_ => new RunningStatistics()).ToArray();
    }

    public long UnexpectedSampleCount { get; private set; }

    public bool IsComplete => RowCount >= _maxRows;

    /// <summary>Rows finished so far, held here or not.</summary>
    internal int RowCount { get; private set; }

    /// <summary>From the first row to the last, by the timestamps on them.</summary>
    internal TimeSpan RowSpan => RowCount > 1 ? _lastRowTimestamp - _firstTimestamp!.Value : TimeSpan.Zero;

    /// <summary>
    /// Whether the row budget filled while the capture was <b>still running</b> — the honest answer
    /// to "was there more data?".
    /// </summary>
    /// <remarks>
    /// Latched here rather than left to be read off the row count afterwards, which is the same
    /// number for two different outcomes: <see cref="Complete"/> closes the row that was still being
    /// filled when the window ended, and that flush alone can bring the count up to the budget on a
    /// capture the budget had nothing to do with. A caller told the budget stopped it would go back
    /// for a continuation that does not exist.
    /// </remarks>
    internal bool RowBudgetFilled { get; private set; }

    /// <summary>Samples that landed in a row. Lower than the capture's sample count when channels were unexpected.</summary>
    internal long SampleCount { get; private set; }

    /// <summary>
    /// Statistics per column over every sample this sink was given, including the one that found
    /// the row budget full and so is in no row.
    /// </summary>
    /// <param name="labels">What each column was called and measured in, in column order; volts when null.</param>
    internal IReadOnlyList<ChannelStatistics> Statistics(IReadOnlyList<ChannelLabel>? labels = null) =>
        _columns.Select((column, i) => _statistics[i].ToResult(
            column,
            labels?[i] ?? new ChannelLabel(null, column.Type == ChannelType.Digital ? null : SampleValueUnits.Volts))).ToList();

    public bool Add(LiveSample sample)
    {
        if (IsComplete)
        {
            return false;
        }

        var key = ChannelKey.For(sample.Channel);
        if (!_columnIndex.TryGetValue(key, out var index))
        {
            UnexpectedSampleCount++;
            return true;
        }

        var value = sample.Sample.ScaledValue;
        var timestamp = sample.Sample.Timestamp;
        _firstTimestamp ??= timestamp;
        _statistics[index].Add(value, (timestamp - _firstTimestamp.Value).TotalMilliseconds);

        if (_open is null)
        {
            OpenRow(timestamp, sample.Sample.DeviceTimestamp);
        }
        else if (timestamp != _openTimestamp || _open[index].HasValue)
        {
            CloseRow(duringCapture: true);
            if (IsComplete)
            {
                return false;
            }

            OpenRow(timestamp, sample.Sample.DeviceTimestamp);
        }

        _open![index] = value;
        SampleCount++;
        return true;
    }

    /// <summary>
    /// Closes the row still being filled when the capture ended. A capture bounded by time can stop
    /// part-way through a tick, and that row is real data — one channel short, not wrong.
    /// </summary>
    internal IReadOnlyList<CaptureRow> Complete()
    {
        if (_open is not null && !IsComplete)
        {
            CloseRow(duringCapture: false);
        }

        return _rows;
    }

    private void OpenRow(DateTime timestamp, uint? deviceTimestamp)
    {
        _open = new double?[_columns.Count];
        _openTimestamp = timestamp;
        _openDeviceTimestamp = deviceTimestamp;
    }

    /// <param name="duringCapture">
    /// False for the final flush from <see cref="Complete"/>, which is what keeps that row from
    /// being mistaken for the budget filling — see <see cref="RowBudgetFilled"/>.
    /// </param>
    private void CloseRow(bool duringCapture)
    {
        // JSON has no NaN or infinity: one left here would fail the whole result. Cleared only now,
        // because until the row closes a value is also what says the channel has reported.
        for (var i = 0; i < _open!.Length; i++)
        {
            if (_open[i] is { } value && !double.IsFinite(value))
            {
                _open[i] = null;
            }
        }

        _keep(new CaptureRow(_openTimestamp, _openDeviceTimestamp, _open));
        _open = null;
        _lastRowTimestamp = _openTimestamp;
        RowCount++;

        if (duringCapture && IsComplete)
        {
            RowBudgetFilled = true;
        }
    }
}
