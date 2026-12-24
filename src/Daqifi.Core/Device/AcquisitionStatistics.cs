using System;
using System.Collections.Generic;
using System.Diagnostics;
using Daqifi.Core.Channel;

namespace Daqifi.Core.Device;

/// <summary>
/// Measures the health of a live acquisition as the host actually experiences it: how many
/// samples each channel produced, the rate they really arrived at, how far apart they were, and
/// the range of values they carried. Attach one to a streaming device, stream, then read a
/// <see cref="Snapshot"/>.
/// </summary>
/// <remarks>
/// <para>
/// "Am I actually getting 1 kHz, or am I losing frames?" is the first question about any
/// acquisition, and nothing in Core could answer it. <see cref="TimestampGapDetector"/> flags
/// individual gaps as they happen and <see cref="DaqifiStreamingDevice.DroppedLiveSampleCount"/>
/// counts what a slow consumer discarded, but neither adds up to a measured rate; the device's
/// own <c>SYSTem:STReam:STATS?</c> counters describe what the firmware believes it sent, not what
/// arrived. This is the host-side account, ported from daqifi-desktop's <c>SummaryLogger</c>
/// (issue #502) so every Core consumer has it rather than just the desktop app.
/// </para>
/// <para>
/// <b>Opt-in, and free when nobody opts in.</b> This is an observer over the per-channel
/// <see cref="IChannel.SampleReceived"/> events the decode pipeline already raises — the same
/// seam <see cref="DaqifiStreamingDevice.StreamSamplesAsync"/> uses — not a second decode path
/// and not a hook inside the existing one. With no instance attached there is no subscriber, so
/// the decode path runs exactly the code it ran before this type existed. With one attached,
/// recording a sample allocates nothing.
/// </para>
/// <para>
/// Two ways to feed it, and they can be mixed:
/// </para>
/// <code>
/// // Attached: every decoded sample on every channel, for as long as it is not disposed.
/// using var stats = new AcquisitionStatistics(device);
/// device.StartStreaming();
/// await Task.Delay(TimeSpan.FromSeconds(5));
/// var snapshot = stats.Snapshot();
///
/// // Fed by hand: whatever a consumer chooses to pass it.
/// var stats = new AcquisitionStatistics();
/// await foreach (var sample in device.StreamSamplesAsync(ct)) stats.Record(sample);
/// </code>
/// <para>
/// An attached instance follows the device across a status message that replaces the channel
/// objects: it resubscribes to the new channels, and because a channel is tracked by its type and
/// number rather than by object identity, its statistics carry across the swap instead of
/// splitting in two.
/// </para>
/// <para>
/// Thread-safe. Samples arrive on the device's message-consumer thread while
/// <see cref="Snapshot"/> and <see cref="Reset"/> are called from wherever the consumer lives.
/// </para>
/// <para>
/// A device that sends a frame out of order gets a reconstructed timestamp that moves backwards
/// (see <c>TimestampProcessor</c>), which the device-clock figures are built to survive rather
/// than to hide: the backwards step is excluded from the jitter bounds, the span the device-clock
/// rate is measured over runs between the earliest and latest timestamps seen, and
/// <see cref="ChannelAcquisitionStatistics.OutOfOrderSampleCount"/> reports that it happened.
/// </para>
/// <para>
/// <b>Deliberate departures from the desktop original</b>, each a defect there rather than a
/// design choice: minimum and maximum value are seeded from the first sample (desktop left them
/// at zero, so a channel sitting at 4.5 V reported a minimum of 0); means divide by the number of
/// samples actually seen (desktop divided by a configured window size, so a partly-filled window
/// under-reported and an over-filled one over-reported); and a window runs until it is
/// <see cref="Reset"/> rather than being swapped out automatically every N samples.
/// </para>
/// <para>
/// A sample whose value is NaN or an infinity is counted in
/// <see cref="ChannelAcquisitionStatistics.NonFiniteSampleCount"/> and kept out of the minimum,
/// maximum and mean, so one bad reading cannot turn a channel's mean into NaN for the rest of the
/// window. It still counts as a sample that arrived: the sample count, rates, intervals and
/// latency include it.
/// </para>
/// </remarks>
public sealed class AcquisitionStatistics : IDisposable
{
    /// <summary>
    /// The host clock. Local time, matching <see cref="TimestampProcessor"/> — the timestamps on
    /// the samples being measured against it are local, and subtracting a UTC reading from one of
    /// those would report the machine's UTC offset as acquisition latency.
    /// </summary>
    private static readonly Func<DateTime> SystemClock = () => DateTime.Now;

    /// <summary>
    /// How far the host clock must move away from the steady clock between two samples to count as
    /// a step. Well above what a time server corrects in small amounts and above a slow thread,
    /// and below any daylight-saving change.
    /// </summary>
    private static readonly long SmallestClockStepTicks = TimeSpan.FromSeconds(1).Ticks;

    /// <summary>
    /// Guards every mutable field below. Held for the duration of a record, which is a handful of
    /// comparisons on already-extracted values — no channel property is read and no event is
    /// raised while it is held.
    /// </summary>
    private readonly Lock _lock = new();

    /// <summary>
    /// Per-channel accumulators, keyed by channel type and number rather than by channel
    /// instance: a status message replaces the device's channel objects wholesale, and keying by
    /// instance would restart every channel's statistics each time that happened.
    /// </summary>
    private readonly Dictionary<(ChannelType Type, int Number), ChannelState> _channels =
        new Dictionary<(ChannelType Type, int Number), ChannelState>();

    private readonly Func<DateTime> _clock;

    /// <summary>
    /// Time since some fixed moment, which a change of the computer's clock does not move. Used
    /// only to find such a change: this clock stops on some systems while the computer sleeps, so
    /// it cannot measure the window by itself.
    /// </summary>
    private readonly Func<TimeSpan> _steadyClock;

    /// <summary>
    /// The device this instance attached to, or <c>null</c> when it is fed by hand. Held only to
    /// unsubscribe from <see cref="IStreamingDevice.ChannelsPopulated"/> on disposal.
    /// </summary>
    private readonly IStreamingDevice? _device;

    /// <summary>
    /// The channels currently subscribed to. Replaced wholesale when the device repopulates.
    /// </summary>
    private IReadOnlyList<IChannel> _subscribed = Array.Empty<IChannel>();

    private bool _disposed;

    private DateTime _startedAt;
    private long _totalSampleCount;
    private DateTime _firstReceivedAt;
    private DateTime _lastReceivedAt;
    private long _firstReceivedTicks;
    private long _lastReceivedTicks;
    private TimeSpan _lastSteady;

    /// <summary>
    /// How far the host clock was moved in this window, in ticks. Taken off every reading that a
    /// span is measured with, so a step of the clock is not counted as time that passed.
    /// </summary>
    private long _clockStepTicks;

    /// <summary>
    /// How far the host clock was moved since the stream took its reading for its first timestamp,
    /// in ticks. Not the same as <see cref="_clockStepTicks"/> once a stream starts after a step.
    /// </summary>
    private long _streamStepTicks;
    private long _minLatencyTicks;
    private long _maxLatencyTicks;

    /// <summary>
    /// Running total of per-sample latency, in ticks, as a <see cref="double"/> so a long
    /// acquisition cannot overflow the accumulator. Ticks are integral and far below 2^53 even
    /// for hours of streaming, so the sum stays exact.
    /// </summary>
    private double _latencyTicksSum;

    /// <summary>
    /// Creates an aggregator that records only what is handed to <see cref="Record(LiveSample)"/>
    /// or <see cref="Record(IChannel, IDataSample)"/>, subscribing to nothing.
    /// </summary>
    public AcquisitionStatistics()
        : this(null, null, null)
    {
    }

    /// <summary>
    /// Creates an aggregator attached to a device: every sample decoded on any of its channels is
    /// recorded until this instance is disposed.
    /// </summary>
    /// <remarks>
    /// Attaching does not start or stop streaming, and samples that arrived before it was created
    /// are not recovered — the measurement window begins here.
    /// </remarks>
    /// <param name="device">The device whose channels to observe.</param>
    /// <exception cref="ArgumentNullException"><paramref name="device"/> is <c>null</c>.</exception>
    public AcquisitionStatistics(IStreamingDevice device)
        : this(device ?? throw new ArgumentNullException(nameof(device)), null, null)
    {
    }

    /// <summary>
    /// Shared constructor; the <paramref name="clock"/> seam lets tests drive host-time readings
    /// (arrival rate, latency) deterministically instead of racing the wall clock.
    /// </summary>
    /// <param name="device">The device to attach to, or <c>null</c> to record only what is handed over.</param>
    /// <param name="clock">The host clock to read, or <c>null</c> for <see cref="DateTime.Now"/>.</param>
    /// <param name="steadyClock">
    /// The clock that a step of <paramref name="clock"/> does not move, or <c>null</c> for the
    /// monotonic system clock, or for <paramref name="clock"/> itself when that is given.
    /// </param>
    internal AcquisitionStatistics(
        IStreamingDevice? device, Func<DateTime>? clock, Func<TimeSpan>? steadyClock = null)
    {
        _clock = clock ?? SystemClock;
        _steadyClock = steadyClock
            ?? (clock is null
                ? static () => Stopwatch.GetElapsedTime(0)
                : () => new TimeSpan(clock().Ticks));
        _startedAt = _clock();
        _device = device;

        if (device == null)
        {
            return;
        }

        device.ChannelsPopulated += OnChannelsPopulated;
        Subscribe(device.GetChannelsSnapshot());
    }

    /// <summary>
    /// Takes a point-in-time reading of the current measurement window.
    /// </summary>
    /// <remarks>
    /// Allocates — it builds an immutable result — so poll it at a display cadence rather than per
    /// sample. Remains readable after disposal, so a consumer can detach and then report.
    /// </remarks>
    /// <returns>The statistics accumulated since construction or the last <see cref="Reset"/>.</returns>
    public AcquisitionStatisticsSnapshot Snapshot()
    {
        lock (_lock)
        {
            var channels = new List<ChannelAcquisitionStatistics>(_channels.Count);
            foreach (var pair in _channels)
            {
                var state = pair.Value;
                var hasValues = state.ValueSampleCount > 0;
                channels.Add(new ChannelAcquisitionStatistics
                {
                    ChannelType = pair.Key.Type,
                    ChannelNumber = pair.Key.Number,
                    Name = state.Name,
                    SampleCount = state.SampleCount,
                    EarliestSampleTimestamp = state.EarliestTimestamp,
                    LatestSampleTimestamp = state.LatestTimestamp,
                    FirstReceivedAt = state.FirstReceivedAt,
                    LastReceivedAt = state.LastReceivedAt,
                    ReceivedSpan = new TimeSpan(state.LastReceivedTicks - state.FirstReceivedTicks),
                    MinimumSampleInterval = new TimeSpan(state.MinIntervalTicks),
                    MaximumSampleInterval = new TimeSpan(state.MaxIntervalTicks),
                    OutOfOrderSampleCount = state.OutOfOrderCount,

                    // A channel whose every sample was non-finite has no value to report. NaN
                    // says "no value" without inventing one -- a zero here would read as a real
                    // extreme -- and a ValueSampleCount of 0 says why.
                    MinimumValue = hasValues ? state.MinValue : double.NaN,
                    MaximumValue = hasValues ? state.MaxValue : double.NaN,
                    MeanValue = hasValues ? state.ValueSum / state.ValueSampleCount : double.NaN,
                    Unit = state.Scaling?.Unit,
                    ValueSampleCount = state.ValueSampleCount,
                    NonFiniteSampleCount = state.NonFiniteCount
                });
            }

            // Device order — analog first, then digital, ascending within each — so a caller
            // rendering these next to the device's own Channels collection sees the same order
            // rather than whatever the ChannelType enum happens to declare.
            channels.Sort(static (left, right) =>
            {
                var byType = TypeRank(left.ChannelType).CompareTo(TypeRank(right.ChannelType));
                return byType != 0
                    ? byType
                    : left.ChannelNumber.CompareTo(right.ChannelNumber);
            });

            var hasSamples = _totalSampleCount > 0;
            return new AcquisitionStatisticsSnapshot
            {
                StartedAt = _startedAt,
                TotalSampleCount = _totalSampleCount,
                FirstReceivedAt = hasSamples ? _firstReceivedAt : DateTime.MinValue,
                LastReceivedAt = hasSamples ? _lastReceivedAt : DateTime.MinValue,
                ReceivedSpan = new TimeSpan(_lastReceivedTicks - _firstReceivedTicks),
                MinimumLatency = hasSamples ? new TimeSpan(_minLatencyTicks) : TimeSpan.Zero,
                MaximumLatency = hasSamples ? new TimeSpan(_maxLatencyTicks) : TimeSpan.Zero,
                MeanLatency = hasSamples ? new TimeSpan((long)(_latencyTicksSum / _totalSampleCount)) : TimeSpan.Zero,
                Channels = channels
            };
        }
    }

    /// <summary>
    /// Discards everything accumulated so far and starts a new measurement window. Attachment is
    /// unaffected — an attached instance keeps recording into the new window.
    /// </summary>
    public void Reset()
    {
        var now = _clock();
        lock (_lock)
        {
            _channels.Clear();
            _startedAt = now;
            _totalSampleCount = 0;
            _firstReceivedAt = default;
            _lastReceivedAt = default;
            _firstReceivedTicks = 0;
            _lastReceivedTicks = 0;
            _clockStepTicks = 0;
            _streamStepTicks = 0;
            _minLatencyTicks = 0;
            _maxLatencyTicks = 0;
            _latencyTicksSum = 0.0;
        }
    }

    /// <summary>
    /// Records one sample from <see cref="DaqifiStreamingDevice.StreamSamplesAsync"/>.
    /// </summary>
    /// <param name="sample">The channel-attributed sample to record.</param>
    /// <exception cref="ArgumentNullException"><paramref name="sample"/> is <c>null</c>.</exception>
    public void Record(LiveSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        Record(sample.Channel, sample.Sample);
    }

    /// <summary>
    /// Records one sample against a channel.
    /// </summary>
    /// <remarks>
    /// Ignored once this instance has been disposed. Disposal exists to detach from a live device,
    /// and a sample already in flight on the decode thread when that happens must not turn into an
    /// exception thrown from an event handler on the decode path.
    /// </remarks>
    /// <param name="channel">The channel the sample belongs to.</param>
    /// <param name="sample">The sample to record.</param>
    /// <exception cref="ArgumentNullException"><paramref name="channel"/> or <paramref name="sample"/> is <c>null</c>.</exception>
    public void Record(IChannel channel, IDataSample sample)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(sample);

        // Channel and sample members are read here rather than under the lock: the channel's
        // properties take the channel's own lock, and reaching for one while holding this one
        // would nest the two locks on the decode thread for no benefit.
        RecordCore(channel.Type, channel.ChannelNumber, channel.Name, sample.Timestamp,
            sample.ScaledValue, sample.Scaling);
    }

    /// <summary>
    /// Detaches from the device, if one was attached. The accumulated statistics remain readable.
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            if (_device != null)
            {
                _device.ChannelsPopulated -= OnChannelsPopulated;
            }

            foreach (var channel in _subscribed)
            {
                channel.SampleReceived -= OnSampleReceived;
            }

            _subscribed = Array.Empty<IChannel>();
        }
    }

    /// <summary>
    /// Folds the gap between one sample's timestamp and the previous one's into a channel's
    /// jitter bounds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A negative gap is not a gap. <c>TimestampProcessor</c> reconstructs a time that moves
    /// backwards when the device sends a frame out of order, and folding that in would report a
    /// negative minimum interval — a number that reads as jitter but is really a statement about
    /// frame ordering. It is counted instead, which is the same policy
    /// <see cref="TimestampGapDetector"/> already applies to non-positive deltas. Zero, on the
    /// other hand, is kept: firmware that stamps consecutive samples with the same tick value at
    /// high rates is telling the truth about its own clock.
    /// </para>
    /// <para>
    /// "Out of order" here means behind the channel's high-water mark, not merely behind the
    /// sample recorded immediately before — so a run of samples that all sit behind it is counted
    /// once each. That is the definition
    /// <see cref="ChannelAcquisitionStatistics.OutOfOrderSampleCount"/> documents, and the one
    /// that keeps a rewind from being followed by a compensating forward jump that would be
    /// reported as a gap.
    /// </para>
    /// </remarks>
    /// <param name="state">The channel's accumulators.</param>
    /// <param name="intervalTicks">
    /// The gap since the furthest-advanced timestamp seen on this channel, which is negative
    /// exactly when this sample's timestamp precedes it.
    /// </param>
    private static void RecordInterval(ChannelState state, long intervalTicks)
    {
        if (intervalTicks < 0)
        {
            state.OutOfOrderCount++;
            return;
        }

        if (state.ForwardIntervalCount == 0)
        {
            state.MinIntervalTicks = intervalTicks;
            state.MaxIntervalTicks = intervalTicks;
        }
        else if (intervalTicks < state.MinIntervalTicks)
        {
            state.MinIntervalTicks = intervalTicks;
        }
        else if (intervalTicks > state.MaxIntervalTicks)
        {
            state.MaxIntervalTicks = intervalTicks;
        }

        state.ForwardIntervalCount++;
    }

    /// <summary>
    /// Folds one finite value into a channel's value figures: extremes, sum and the count they
    /// were computed from.
    /// </summary>
    /// <param name="state">The channel's accumulators.</param>
    /// <param name="value">The sample's value; the caller has already established it is finite.</param>
    /// <param name="scaling">The scaling <paramref name="value"/> was produced by, or <c>null</c>.</param>
    private static void RecordValue(ChannelState state, double value, ChannelScaling? scaling)
    {
        // A channel's scaling can be reassigned mid-session -- IScaledChannel documents it
        // ("every sample decoded from then on carries it"), and samples keep the scaling
        // that was in force when they were decoded. So one window can genuinely contain
        // samples in two different units.
        //
        // Aggregating across that is meaningless: a min in PSI and a max in Bar are not
        // extremes of anything, and reporting only the newest unit would put a label on
        // them that is actively false. When the scaling changes, the VALUE accumulators
        // restart from this sample, so the three value figures always describe exactly one
        // scaling. ValueSampleCount says how many samples that is, so the restart is
        // visible rather than an unexplained gap against SampleCount.
        //
        // Compared on the whole scaling, not just the unit: a gain change that keeps the
        // unit still makes earlier readings incomparable. ChannelScaling is a record, so
        // this is structural equality.
        //
        // Timing, ordering and count statistics are unaffected by scaling and continue
        // across the change untouched.
        var scalingChanged = state.ValueSampleCount > 0 && !Equals(scaling, state.Scaling);
        state.Scaling = scaling;

        if (state.ValueSampleCount == 0 || scalingChanged)
        {
            // Seeded from the first value under this scaling, not left at zero: a channel
            // that never reads anywhere near zero must not report zero as its extreme.
            state.MinValue = value;
            state.MaxValue = value;
            state.ValueSum = 0.0;
            state.ValueSampleCount = 0;
        }
        else if (value < state.MinValue)
        {
            state.MinValue = value;
        }
        else if (value > state.MaxValue)
        {
            state.MaxValue = value;
        }

        state.ValueSum += value;
        state.ValueSampleCount++;
    }

    /// <summary>
    /// Orders channel types the way a device lists its channels: analog first, then digital.
    /// </summary>
    private static int TypeRank(ChannelType type) => type == ChannelType.Analog ? 0 : 1;

    /// <summary>
    /// Folds one sample into the accumulators.
    /// </summary>
    /// <param name="type">The sample's channel type.</param>
    /// <param name="number">The sample's channel number.</param>
    /// <param name="name">The channel's name as it reads now.</param>
    /// <param name="timestamp">The sample's device-derived timestamp.</param>
    /// <param name="value">
    /// The sample's value in the unit the channel is configured to report -- <c>ScaledValue</c>,
    /// not <c>Value</c>. The word "scaled" is overloaded here: <c>IDataSample.Value</c> is
    /// already calibration-scaled (volts), while <c>ScaledValue</c> additionally applies the
    /// channel's <c>ChannelScaling</c> (e.g. PSI). These statistics report the latter, so they
    /// mean what the channel was configured to mean (issue #534).
    /// </param>
    /// <param name="scaling">
    /// The transform <paramref name="value"/> was produced by, or <c>null</c> when the channel
    /// has none. Kept so a consumer can tell volts from engineering units -- without it the
    /// snapshot reports three bare numbers whose meaning cannot be recovered, because it has
    /// already consumed the samples they came from -- and so a change of scaling mid-window can
    /// be detected.
    /// </param>
    private void RecordCore(ChannelType type, int number, string name, DateTime timestamp,
        double value, ChannelScaling? scaling)
    {
        var now = _clock();
        var steady = _steadyClock();

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            if (_totalSampleCount > 0)
            {
                FollowClockStep(now, steady, timestamp);
            }

            _lastSteady = steady;
            var receivedTicks = now.Ticks - _clockStepTicks;

            var key = (type, number);
            if (!_channels.TryGetValue(key, out var state))
            {
                state = new ChannelState();
                _channels[key] = state;
            }

            state.Name = name;

            // A NaN or an infinity is still a sample that arrived -- it counts toward the sample
            // count, the rates, the intervals and the latency like any other -- but it is not a
            // value. Added to the running sum it would turn the mean into NaN for the rest of the
            // window, and as the seed for the extremes it would freeze them there, since every
            // comparison against NaN is false. So it is counted on its own and kept out of the
            // value figures entirely, scaling bookkeeping included: those figures describe the
            // finite samples, and the scaling Unit names is the one they were taken under.
            if (double.IsFinite(value))
            {
                RecordValue(state, value, scaling);
            }
            else
            {
                state.NonFiniteCount++;
            }

            if (state.SampleCount == 0)
            {
                state.EarliestTimestamp = timestamp;
                state.LatestTimestamp = timestamp;
                state.FirstReceivedAt = now;
                state.FirstReceivedTicks = receivedTicks;
            }
            else
            {
                // Measured against the furthest-advanced timestamp seen, not against whichever
                // sample happened to be recorded last. A stale frame rewinds the clock and the
                // frame after it jumps forward again to roughly where it was; measuring that
                // jump from the rewound value would report the whole rewind as a gap, which is
                // an artifact of the reordering rather than a stall in the data.
                RecordInterval(state, timestamp.Ticks - state.LatestTimestamp.Ticks);

                // Extremes rather than first-and-last, so the span the device-clock rate is
                // measured over survives a timestamp that moves backwards. Identical to
                // first-and-last whenever the device's timestamps advance, which is the norm.
                if (timestamp < state.EarliestTimestamp)
                {
                    state.EarliestTimestamp = timestamp;
                }

                if (timestamp > state.LatestTimestamp)
                {
                    state.LatestTimestamp = timestamp;
                }
            }

            state.LastReceivedAt = now;
            state.LastReceivedTicks = receivedTicks;
            state.SampleCount++;

            // A stream's timestamps count on from the host clock as it read at its first frame. So
            // after a step they match the reading without the step, until a new stream starts and
            // matches the clock as it reads now. From then on only later steps are taken off.
            var latencyTicks = now.Ticks - _streamStepTicks - timestamp.Ticks;
            var newStreamLatencyTicks = now.Ticks - timestamp.Ticks;
            if (Math.Abs(newStreamLatencyTicks) < Math.Abs(latencyTicks))
            {
                _streamStepTicks = 0;
                latencyTicks = newStreamLatencyTicks;
            }

            if (_totalSampleCount == 0)
            {
                _firstReceivedAt = now;
                _firstReceivedTicks = receivedTicks;
                _minLatencyTicks = latencyTicks;
                _maxLatencyTicks = latencyTicks;
            }
            else
            {
                if (latencyTicks < _minLatencyTicks)
                {
                    _minLatencyTicks = latencyTicks;
                }

                if (latencyTicks > _maxLatencyTicks)
                {
                    _maxLatencyTicks = latencyTicks;
                }
            }

            _latencyTicksSum += latencyTicks;
            _lastReceivedAt = now;
            _lastReceivedTicks = receivedTicks;
            _totalSampleCount++;
        }
    }

    /// <summary>
    /// Finds out whether the computer's clock was changed since the last sample (daylight saving,
    /// or set by hand), and if so takes the change out of the time this window measures.
    /// </summary>
    /// <remarks>
    /// The host clock behind the steady clock is always a step back. The host clock ahead of it is
    /// a step forward, or a computer that slept while the steady clock stood still. The sample
    /// tells the two apart: a device that kept running through the sleep has a timestamp that moved
    /// on with the host clock, while a step moves the host clock away from it.
    /// </remarks>
    /// <param name="now">The host clock when this sample was recorded.</param>
    /// <param name="steady">The steady clock at the same moment.</param>
    /// <param name="timestamp">The sample's device-derived timestamp.</param>
    private void FollowClockStep(DateTime now, TimeSpan steady, DateTime timestamp)
    {
        var stepTicks = now.Ticks - _lastReceivedAt.Ticks - (steady - _lastSteady).Ticks;
        if (Math.Abs(stepTicks) < SmallestClockStepTicks)
        {
            return;
        }

        var latencyTicks = now.Ticks - _streamStepTicks - timestamp.Ticks;
        if (stepTicks < 0 || Math.Abs(latencyTicks - stepTicks) < Math.Abs(latencyTicks))
        {
            _clockStepTicks += stepTicks;
            _streamStepTicks += stepTicks;
        }
    }

    /// <summary>
    /// Moves the subscription to the channel objects a status message has just installed.
    /// </summary>
    private void OnChannelsPopulated(object? sender, ChannelsPopulatedEventArgs e) =>
        Subscribe(e.Channels);

    /// <summary>
    /// Subscribes to a set of channels, dropping whatever was subscribed before.
    /// </summary>
    /// <param name="channels">
    /// A snapshot of the device's channels. Both callers hand over a copy the device has already
    /// taken under its own lock, so it is safe to hold on to.
    /// </param>
    private void Subscribe(IReadOnlyList<IChannel> channels)
    {
        // Swap and resubscribe as one step. Two populations racing each other could otherwise
        // interleave into a channel that is subscribed twice and never fully unsubscribed —
        // every sample on it counted twice, for the rest of the session. Safe to hold across the
        // event accessors: they are field-like events, so they take no lock of their own, and a
        // sample arriving concurrently has already read everything it needs off its channel
        // before it reaches for this lock.
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            foreach (var channel in _subscribed)
            {
                channel.SampleReceived -= OnSampleReceived;
            }

            _subscribed = channels;

            foreach (var channel in channels)
            {
                channel.SampleReceived += OnSampleReceived;
            }
        }
    }

    /// <summary>
    /// The decode path's entry point into this aggregator. Records unconditionally: what a sample
    /// is worth measuring is the caller's business, not this handler's.
    /// </summary>
    private void OnSampleReceived(object? sender, SampleReceivedEventArgs e) =>
        RecordCore(e.Channel.Type, e.Channel.ChannelNumber, e.Channel.Name, e.Sample.Timestamp,
            e.Sample.ScaledValue, e.Sample.Scaling);

    /// <summary>
    /// One channel's mutable accumulators. A class rather than a struct so it can be updated in
    /// place through a dictionary lookup, which is what keeps recording allocation-free.
    /// </summary>
    private sealed class ChannelState
    {
        internal string Name = string.Empty;
        internal ChannelScaling? Scaling;
        internal long ValueSampleCount;
        internal long SampleCount;

        /// <summary>The extremes of the timestamps seen, which the device-clock span is measured over.</summary>
        internal DateTime EarliestTimestamp;
        internal DateTime LatestTimestamp;

        internal DateTime FirstReceivedAt;
        internal DateTime LastReceivedAt;

        /// <summary>The same two readings without the steps of the host clock, in ticks.</summary>
        internal long FirstReceivedTicks;
        internal long LastReceivedTicks;
        internal long MinIntervalTicks;
        internal long MaxIntervalTicks;

        /// <summary>
        /// How many non-negative intervals have been folded in; zero means the bounds above are
        /// unseeded. Not the same as <see cref="SampleCount"/> minus one once
        /// <see cref="OutOfOrderCount"/> is non-zero.
        /// </summary>
        internal long ForwardIntervalCount;

        internal long OutOfOrderCount;

        /// <summary>
        /// Samples whose value was NaN or an infinity. Counted in <see cref="SampleCount"/> but
        /// kept out of every value figure.
        /// </summary>
        internal long NonFiniteCount;

        internal double MinValue;
        internal double MaxValue;
        internal double ValueSum;
    }
}
