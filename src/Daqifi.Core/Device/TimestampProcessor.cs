using System.Collections.Concurrent;

namespace Daqifi.Core.Device;

/// <summary>
/// Processes device timestamps and handles uint32 rollover scenarios.
/// This class maintains per-device state to correctly calculate system timestamps
/// from device clock cycles during streaming.
/// </summary>
/// <remarks>
/// <para>
/// Device timestamps are 32-bit unsigned integers representing clock cycles.
/// At 50MHz (20ns tick period), the counter rolls over approximately every 85.9 seconds.
/// This processor detects rollover and calculates accurate elapsed time.
/// </para>
/// <para>
/// The tick period defaults to 20ns (50MHz) but should be set per device from the
/// device-reported timestamp frequency (the <c>timestamp_freq</c> field of the protobuf
/// system info message, surfaced as <see cref="DaqifiDevice.TimestampFrequencyHz"/>) via
/// <see cref="SetTimestampFrequency"/>. Devices without a configured frequency fall back
/// to the processor-wide <see cref="TickPeriod"/>; that fallback is reported by
/// <see cref="TimestampResult.UsedFallbackTickPeriod"/> and can be checked up front with
/// <see cref="HasTimestampFrequency"/>, since a device whose real clock differs from the
/// fallback otherwise produces timestamps wrong by a constant factor with no error at all.
/// </para>
/// <para>
/// Configured frequencies are device configuration rather than session state, so neither
/// <see cref="Reset"/> nor <see cref="ResetAll"/> discards them; both only clear session
/// baselines. Clear a device's frequency explicitly with <c>SetTimestampFrequency(id, 0)</c>.
/// </para>
/// <para>
/// A counter value lower than the previous one has two readings: a forward step across the
/// wrap, or a frame that arrived out of order (a step back). The processor picks the reading
/// that is closer to the host time that elapsed between the two frames, measured on a
/// monotonic clock. In practice, the forward reading wins when it is less than half a counter
/// period plus that host elapsed time. A real stream gap across the wrap therefore stays a
/// forward step (which a gap detector can then see), while a frame that arrives out of order with no
/// host time between it and its predecessor still reads as a step back. The limit scales
/// with the tick frequency: at 42 MHz one period is about 102.3 s (issue #1090; a fixed
/// 10-second limit used to turn every real gap of more than 10 s across the wrap into a step
/// back of a period minus the gap).
/// </para>
/// <para>
/// This class is thread-safe and can be used with multiple devices simultaneously.
/// </para>
/// </remarks>
public sealed class TimestampProcessor : ITimestampProcessor
{
    /// <summary>
    /// Default tick period in seconds (20 nanoseconds = 20E-9 seconds), corresponding to a
    /// 50 MHz clock.
    /// </summary>
    /// <remarks>
    /// This is a historical default, not a measurement of any shipped board: current firmware
    /// reports a 42 MHz timestamp clock, so relying on this value instead of the
    /// device-reported frequency scales every reconstructed timestamp by roughly 1.19. Always
    /// prefer <see cref="SetTimestampFrequency"/> with the device's own figure, and use
    /// <see cref="HasTimestampFrequency"/> to find out whether that has happened.
    /// </remarks>
    public const double DefaultTickPeriod = 20E-9;

    /// <summary>
    /// Default timestamp clock frequency in Hz (50 MHz), corresponding to
    /// <see cref="DefaultTickPeriod"/>. See that field for why it should not be relied on in
    /// place of the device-reported frequency.
    /// </summary>
    public const uint DefaultTimestampFrequencyHz = 50_000_000;

    /// <summary>
    /// The number of ticks in one full period of the 32-bit device counter (2^32).
    /// </summary>
    private const double CounterPeriodTicks = 4_294_967_296.0;

    private readonly ConcurrentDictionary<string, DeviceTimestampState> _deviceStates = new();
    private readonly ConcurrentDictionary<string, double> _deviceTickPeriods = new();

    /// <summary>
    /// The monotonic host clock that the elapsed time between frames is measured on. This is
    /// <see cref="TimeProvider.System"/> (whose <c>GetTimestamp</c> is
    /// <c>Stopwatch.GetTimestamp</c>) unless a test supplies a fake one.
    /// </summary>
    private readonly TimeProvider _timeProvider;

    /// <inheritdoc />
    public double TickPeriod { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="TimestampProcessor"/> class
    /// with the default tick period of 20 nanoseconds.
    /// </summary>
    public TimestampProcessor() : this(DefaultTickPeriod)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TimestampProcessor"/> class
    /// with a custom tick period.
    /// </summary>
    /// <param name="tickPeriod">The tick period in seconds.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="tickPeriod"/> is less than or equal to zero.
    /// </exception>
    public TimestampProcessor(double tickPeriod) : this(tickPeriod, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TimestampProcessor"/> class with a custom
    /// tick period and the host clock that the time between frames is measured on.
    /// </summary>
    /// <remarks>
    /// Internal so that <see cref="TimeProvider"/> does not become part of the public surface;
    /// tests use it to control the host elapsed time that resolves a counter wrap.
    /// </remarks>
    /// <param name="tickPeriod">The tick period in seconds.</param>
    /// <param name="timeProvider">The monotonic host clock.</param>
    internal TimestampProcessor(double tickPeriod, TimeProvider timeProvider)
    {
        if (tickPeriod <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tickPeriod), "Tick period must be greater than zero.");
        }

        ArgumentNullException.ThrowIfNull(timeProvider);

        TickPeriod = tickPeriod;
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public void SetTimestampFrequency(string deviceId, uint frequencyHz)
    {
        ArgumentNullException.ThrowIfNull(deviceId);

        if (frequencyHz == 0)
        {
            // Unknown/unreported frequency (e.g., older firmware): revert to the fallback tick period
            _deviceTickPeriods.TryRemove(deviceId, out _);
            return;
        }

        _deviceTickPeriods[deviceId] = 1.0 / frequencyHz;
    }

    /// <inheritdoc />
    public double GetTickPeriod(string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);

        return _deviceTickPeriods.TryGetValue(deviceId, out var tickPeriod) ? tickPeriod : TickPeriod;
    }

    /// <inheritdoc />
    public bool HasTimestampFrequency(string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);

        return _deviceTickPeriods.ContainsKey(deviceId);
    }

    /// <inheritdoc />
    public TimestampResult ProcessTimestamp(string deviceId, uint deviceTimestamp)
    {
        ArgumentNullException.ThrowIfNull(deviceId);

        // Read the device entry once so the fallback flag reported on the result cannot
        // disagree with the tick period actually used for this message.
        var hasDeviceTickPeriod = _deviceTickPeriods.TryGetValue(deviceId, out var deviceTickPeriod);
        var tickPeriod = hasDeviceTickPeriod ? deviceTickPeriod : TickPeriod;
        var usedFallbackTickPeriod = !hasDeviceTickPeriod;
        var state = _deviceStates.GetOrAdd(deviceId, _ => new DeviceTimestampState());

        lock (state.SyncLock)
        {
            // Read under the lock, so that the host stamps of one device are stored in the
            // same order as its frames are processed.
            var hostTimestamp = _timeProvider.GetTimestamp();

            // First message for this device
            if (!state.HasPreviousTimestamp)
            {
                var now = DateTime.Now;
                state.PreviousSystemTimestamp = now;
                state.PreviousDeviceTimestamp = deviceTimestamp;
                state.PreviousHostTimestamp = hostTimestamp;
                state.HasPreviousTimestamp = true;

                return TimestampResult.CreateFirstMessage(now, usedFallbackTickPeriod);
            }

            // Calculate clock cycles between messages, handling rollover
            var previousDeviceTimestamp = state.PreviousDeviceTimestamp;
            var rollover = previousDeviceTimestamp > deviceTimestamp;
            uint clockCyclesBetweenMessages;

            if (rollover)
            {
                // Rollover detected: timestamp wrapped from uint.MaxValue to 0
                var cyclesToMax = uint.MaxValue - previousDeviceTimestamp;
                clockCyclesBetweenMessages = cyclesToMax + deviceTimestamp;
            }
            else
            {
                clockCyclesBetweenMessages = deviceTimestamp - previousDeviceTimestamp;
            }

            var secondsBetweenMessages = clockCyclesBetweenMessages * tickPeriod;

            // A lower counter value is either a forward step across the wrap or a frame that
            // arrived out of order. Let the host clock decide which reading is more plausible
            // (issue #1090).
            if (rollover)
            {
                var hostElapsedSeconds = _timeProvider
                    .GetElapsedTime(state.PreviousHostTimestamp, hostTimestamp)
                    .TotalSeconds;

                if (!IsForwardStepAcrossWrap(
                        secondsBetweenMessages, CounterPeriodTicks * tickPeriod, hostElapsedSeconds))
                {
                    // Out-of-order frame: go backwards in time.
                    clockCyclesBetweenMessages = previousDeviceTimestamp - deviceTimestamp;
                    secondsBetweenMessages = clockCyclesBetweenMessages * tickPeriod * -1;
                }
            }

            var messageTimestamp = state.PreviousSystemTimestamp.AddSeconds(secondsBetweenMessages);

            // Update state for next message
            state.PreviousSystemTimestamp = messageTimestamp;
            state.PreviousDeviceTimestamp = deviceTimestamp;
            state.PreviousHostTimestamp = hostTimestamp;

            return new TimestampResult(
                timestamp: messageTimestamp,
                wasRollover: rollover,
                clockCyclesBetweenMessages: clockCyclesBetweenMessages,
                secondsBetweenMessages: secondsBetweenMessages,
                isFirstMessage: false,
                usedFallbackTickPeriod: usedFallbackTickPeriod);
        }
    }

    /// <inheritdoc />
    public void Reset(string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        _deviceStates.TryRemove(deviceId, out _);
    }

    /// <inheritdoc />
    public void ResetAll()
    {
        // Session baselines only. Device tick periods are static device configuration, not
        // session state: clearing them used to be silent (GetTickPeriod falls back to the
        // 50 MHz default while current firmware clocks at 42 MHz, scaling every reconstructed
        // timestamp by ~1.19), and forced every consumer to re-apply the frequency after each
        // reset behind its own "have I applied it yet" gate. Reset(deviceId) has always
        // preserved them; ResetAll now matches (#398 gap 3). Clear a single device's frequency
        // with SetTimestampFrequency(deviceId, 0).
        _deviceStates.Clear();
    }

    /// <summary>
    /// Decides whether a counter value lower than the previous one is a forward step across the
    /// wrap (<see langword="true"/>) or a frame that arrived out of order
    /// (<see langword="false"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The two readings are <c>forward</c> and <c>forward - period</c>. The method picks the one
    /// closer to the host elapsed time <c>h</c>, which is never negative. That reduces to
    /// <c>forward - h &lt;= period / 2</c>.
    /// </para>
    /// <para>
    /// With no host time (<c>h = 0</c>) this is the usual rule for a wrapping counter: the step
    /// with the smaller magnitude wins. So a forward step of up to half a period is accepted even
    /// when the frames before and after a gap arrive in one burst. Host time extends the forward
    /// reading to a real gap of up to one full period.
    /// </para>
    /// </remarks>
    /// <param name="forwardSeconds">The forward step across the wrap, in seconds.</param>
    /// <param name="counterPeriodSeconds">One period of the 32-bit counter, in seconds.</param>
    /// <param name="hostElapsedSeconds">
    /// The host time between the previous frame and this one, in seconds.
    /// </param>
    internal static bool IsForwardStepAcrossWrap(
        double forwardSeconds, double counterPeriodSeconds, double hostElapsedSeconds)
    {
        return forwardSeconds - Math.Max(0, hostElapsedSeconds) <= counterPeriodSeconds / 2;
    }

    /// <summary>
    /// Internal state tracking for a single device.
    /// </summary>
    private sealed class DeviceTimestampState
    {
        public readonly Lock SyncLock = new();
        public DateTime PreviousSystemTimestamp;
        public uint PreviousDeviceTimestamp;

        /// <summary>
        /// The monotonic host stamp (<see cref="TimeProvider.GetTimestamp"/>) taken when the
        /// previous frame was processed.
        /// </summary>
        public long PreviousHostTimestamp;
        public bool HasPreviousTimestamp;
    }
}
