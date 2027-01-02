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
/// back of a period minus the gap). A step back of more than a second is also compared with how
/// far the device time is behind the host time since the session started, because the frames on both
/// sides of a gap can arrive in one burst after a long stall of the transport.
/// </para>
/// <para>
/// The counter reads the same after a pause of one second and after one of a whole period and one second. After a pause in
/// which more host time than half a period went missing, the processor adds the whole periods that make the device time agree
/// with the host time.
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

    /// <summary>
    /// A step back longer than this is not taken for a frame that arrived out of order without a
    /// look at the time since the session started. The transports deliver in order, so a real one
    /// is a matter of milliseconds.
    /// </summary>
    private const double LongestUncheckedStepBackSeconds = 1.0;

    /// <summary>
    /// How far the host time and the device time may disagree after a pause, for the pause to be taken as longer by whole
    /// counter periods. The frames are live at that look, so the two differ by the delay of the transport.
    /// </summary>
    private const double LongPauseToleranceSeconds = 5.0;

    /// <summary>
    /// How much the monotonic clock and the device time must differ over a pause. If they agree, no time is missing and
    /// somebody only set the wall clock. A transport delivers its frames in batches, which makes up to this difference.
    /// </summary>
    private const double PauseEvidenceSeconds = 1.0;

    /// <summary>
    /// The time over which the delivery is looked at after a pause. Buffered frames bring far more device time than this.
    /// </summary>
    private static readonly TimeSpan LiveDeliveryCheck = TimeSpan.FromSeconds(1);

    private readonly ConcurrentDictionary<string, DeviceTimestampState> _deviceStates = new();
    private readonly ConcurrentDictionary<string, uint> _deviceFrequencies = new();
    private readonly uint _fallbackFrequencyHz;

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

        // Use integer arithmetic for the default and any custom period that is exactly the
        // reciprocal of an integer frequency. Retain other periods at their original precision.
        var frequency = Math.Round(1.0 / tickPeriod);
        if (frequency is >= 1 and <= uint.MaxValue && 1.0 / frequency == tickPeriod)
        {
            _fallbackFrequencyHz = (uint)frequency;
        }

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
            _deviceFrequencies.TryRemove(deviceId, out _);
            return;
        }

        _deviceFrequencies[deviceId] = frequencyHz;
    }

    /// <inheritdoc />
    public double GetTickPeriod(string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);

        return _deviceFrequencies.TryGetValue(deviceId, out var frequencyHz) ? 1.0 / frequencyHz : TickPeriod;
    }

    /// <inheritdoc />
    public bool HasTimestampFrequency(string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);

        return _deviceFrequencies.ContainsKey(deviceId);
    }

    /// <inheritdoc />
    public TimestampResult ProcessTimestamp(string deviceId, uint deviceTimestamp)
    {
        ArgumentNullException.ThrowIfNull(deviceId);

        var state = _deviceStates.GetOrAdd(deviceId, _ => new DeviceTimestampState());

        lock (state.SyncLock)
        {
            // Read the frequency once in processing order. The interval, cumulative time
            // and fallback flag must all use the same clock even if a status frame arrives.
            var usedFallbackTickPeriod = !_deviceFrequencies.TryGetValue(deviceId, out var frequencyHz);
            if (usedFallbackTickPeriod)
            {
                frequencyHz = _fallbackFrequencyHz;
            }
            var tickPeriod = usedFallbackTickPeriod ? TickPeriod : 1.0 / frequencyHz;

            // Read under the lock, so that the host stamps of one device are stored in the
            // same order as its frames are processed.
            var hostTimestamp = _timeProvider.GetTimestamp();
            var hostTime = _timeProvider.GetUtcNow();

            // First message for this device
            if (!state.HasPreviousTimestamp)
            {
                var now = DateTime.Now;
                state.Anchor = now;
                state.SessionStart = now;
                state.HostSessionStart = hostTime;
                state.PreviousHostTime = hostTime;
                state.FrequencyHz = frequencyHz;
                state.PreviousSystemTimestamp = now;
                state.PreviousDeviceTimestamp = deviceTimestamp;
                state.PreviousHostTimestamp = hostTimestamp;
                state.HasPreviousTimestamp = true;

                return TimestampResult.CreateFirstMessage(now, usedFallbackTickPeriod);
            }

            // Calculate clock cycles between messages, handling rollover
            var previousDeviceTimestamp = state.PreviousDeviceTimestamp;
            var rollover = previousDeviceTimestamp > deviceTimestamp;
            // Unsigned subtraction counts the step from uint.MaxValue to zero too (#1190).
            var clockCyclesBetweenMessages = unchecked(deviceTimestamp - previousDeviceTimestamp);

            long signedCycles = clockCyclesBetweenMessages;
            var secondsBetweenMessages = clockCyclesBetweenMessages * tickPeriod;

            // A lower counter value is either a forward step across the wrap or a frame that
            // arrived out of order. Let the host clock decide which reading is more plausible
            // (issue #1090).
            if (rollover)
            {
                var hostElapsedSeconds = _timeProvider
                    .GetElapsedTime(state.PreviousHostTimestamp, hostTimestamp)
                    .TotalSeconds;

                var counterPeriodSeconds = CounterPeriodTicks * tickPeriod;
                if (!IsForwardStepAcrossWrap(secondsBetweenMessages, counterPeriodSeconds, hostElapsedSeconds)
                    && !IsGapInABurst(state, hostTime, secondsBetweenMessages, counterPeriodSeconds))
                {
                    // Out-of-order frame: go backwards in time.
                    clockCyclesBetweenMessages = previousDeviceTimestamp - deviceTimestamp;
                    signedCycles = -(long)clockCyclesBetweenMessages;
                    secondsBetweenMessages = signedCycles * tickPeriod;
                }
            }

            // The counter does not show whole periods, so a longer pause would put every later sample too early.
            var missedPeriods = MissedPeriods(
                state, hostTime, hostTimestamp, secondsBetweenMessages, CounterPeriodTicks * tickPeriod);
            signedCycles += missedPeriods * (long)CounterPeriodTicks;

            // In live delivery, as much host time as device time passes between two frames, also if some are lost in between.
            var isAfterLongPause = state.Pause is not null || missedPeriods > 0;
            var canBeTheLongPause = isAfterLongPause && Math.Abs(
                _timeProvider.GetElapsedTime(state.PreviousHostTimestamp, hostTimestamp).TotalSeconds - secondsBetweenMessages)
                > secondsBetweenMessages / 2;

            // Scale the signed total once per frame. Adding a rounded interval to the last
            // timestamp loses 720 ms in ten minutes at 22 kHz. Keep the interval above for
            // gap detection. Only a real clock change starts a new segment at the last frame.
            var sameClock = frequencyHz == state.FrequencyHz;
            var anchor = sameClock ? state.Anchor : state.PreviousSystemTimestamp;
            var cycles = (sameClock ? state.ElapsedCycles : Int128.Zero) + signedCycles;
            var messageTimestamp = frequencyHz == 0
                ? anchor.AddSeconds((double)cycles * tickPeriod)
                : anchor.AddTicks(checked((long)(cycles * TimeSpan.TicksPerSecond / frequencyHz)));

            // Update state for next message
            state.Anchor = anchor;
            state.ElapsedCycles = cycles;
            state.FrequencyHz = frequencyHz;
            state.PreviousSystemTimestamp = messageTimestamp;
            state.PreviousDeviceTimestamp = deviceTimestamp;
            state.PreviousHostTimestamp = hostTimestamp;
            state.PreviousHostTime = hostTime;

            return new TimestampResult(
                timestamp: messageTimestamp,
                wasRollover: rollover,
                clockCyclesBetweenMessages: clockCyclesBetweenMessages,
                secondsBetweenMessages: secondsBetweenMessages,
                isFirstMessage: false,
                usedFallbackTickPeriod: usedFallbackTickPeriod)
            {
                IsAfterLongPause = isAfterLongPause,
                CanBeTheLongPause = canBeTheLongPause,
                CorrectionSeconds = missedPeriods * CounterPeriodTicks * tickPeriod,
            };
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
    /// Decides whether a step that reads as a long step back, by the host time since the previous
    /// frame, is a real gap across the wrap whose two sides arrived in one burst.
    /// </summary>
    /// <remarks>
    /// <para>
    /// While a transport is stalled, the board fills its buffers and then drops frames. When the
    /// transport goes on, the frames from before and after that gap arrive together, so the host
    /// time between them is about zero. The stall is in the host time since the session started:
    /// the device time is behind it by the length of the stall. The same rule as for one step then
    /// picks the reading that is closer to that lag.
    /// </para>
    /// <para>
    /// The host time is the wall clock here. The monotonic clock stops on some systems while the
    /// computer or the phone sleeps, which is one of the causes of such a stall. A step of the wall
    /// clock itself does no harm: this is asked only for a frame that is otherwise more than
    /// <see cref="LongestUncheckedStepBackSeconds"/> older than the one before it.
    /// </para>
    /// <para>
    /// The whole periods of a longer gap are found by <see cref="MissedPeriods"/>.
    /// </para>
    /// </remarks>
    private static bool IsGapInABurst(
        DeviceTimestampState state, DateTimeOffset hostTime, double forwardSeconds, double counterPeriodSeconds)
    {
        if (counterPeriodSeconds - forwardSeconds <= LongestUncheckedStepBackSeconds)
        {
            return false;
        }

        var hostElapsed = hostTime - state.HostSessionStart;
        var deviceElapsed = state.PreviousSystemTimestamp - state.SessionStart;
        return IsForwardStepAcrossWrap(
            forwardSeconds, counterPeriodSeconds, (hostElapsed - deviceElapsed).TotalSeconds);
    }

    /// <summary>
    /// Returns the whole counter periods that passed without a frame, and that this step therefore lacks.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A stream can go on after a pause longer than one counter period, without a new connection: a computer that slept, or a
    /// WiFi network that was away for some minutes. The counter then reads the same as after a pause that is one or more
    /// periods (102.3 s at 42 MHz) shorter.
    /// </para>
    /// <para>
    /// The host time shows the pause at the first frame after it. But that frame can be one from before the gap, and a board
    /// and a computer that let small pieces through make several gaps out of one pause. All those frames arrive in one burst.
    /// So the periods are added when the burst is over, which is when the device time runs as fast as the host time again. That
    /// takes some seconds, and the frames after the gap stay too early until then. To add them at a gap would be a guess, and a
    /// wrong one would move the rest of the stream.
    /// </para>
    /// <para>
    /// The device time must then agree with the host time, and the monotonic clock must disagree with the device time without
    /// the periods. Without the last rule, a wall clock that is set would be a pause. If nothing fits, the time stays as the
    /// counter gives it.
    /// </para>
    /// <para>
    /// The host time is the wall clock, for the same reason as in <see cref="IsGapInABurst"/>, or the monotonic clock if that
    /// one shows more.
    /// </para>
    /// </remarks>
    private long MissedPeriods(
        DeviceTimestampState state, DateTimeOffset hostTime, long hostTimestamp, double stepSeconds, double counterPeriodSeconds)
    {
        // The usual frame, at the cost of two subtractions.
        if (state.Pause is null
            && (hostTime - state.PreviousHostTime).TotalSeconds - stepSeconds < counterPeriodSeconds / 2
            && _timeProvider.GetElapsedTime(state.PreviousHostTimestamp, hostTimestamp).TotalSeconds - stepSeconds < counterPeriodSeconds / 2)
        {
            return 0;
        }

        var isFirst = state.Pause is null;
        var pause = state.Pause ?? new Pause(state.PreviousHostTime, state.PreviousHostTimestamp, state.PreviousSystemTimestamp);
        var deviceSeconds = (state.PreviousSystemTimestamp - pause.DeviceTime).TotalSeconds + stepSeconds;
        var monotonicSeconds = _timeProvider.GetElapsedTime(pause.HostTimestamp, hostTimestamp).TotalSeconds;
        var missingSeconds = Math.Max((hostTime - pause.HostTime).TotalSeconds, monotonicSeconds) - deviceSeconds;
        if (missingSeconds < counterPeriodSeconds / 2)
        {
            state.Pause = null;
            return 0;
        }

        if (isFirst)
        {
            pause.CheckedAt = hostTimestamp;
            pause.MissingAtCheck = missingSeconds;
            state.Pause = pause;
        }

        var sinceCheck = _timeProvider.GetElapsedTime(pause.CheckedAt, hostTimestamp);
        if (sinceCheck < LiveDeliveryCheck)
        {
            return 0;
        }

        // Less is missing after a burst, and more after another pause.
        var isLive = Math.Abs(pause.MissingAtCheck - missingSeconds) <= sinceCheck.TotalSeconds / 10;
        pause.CheckedAt = hostTimestamp;
        pause.MissingAtCheck = missingSeconds;
        if (!isLive)
        {
            return 0;
        }

        state.Pause = null;
        var periods = Math.Round(missingSeconds / counterPeriodSeconds);
        var fits = Math.Abs(missingSeconds - periods * counterPeriodSeconds) <= LongPauseToleranceSeconds
                   && Math.Abs(monotonicSeconds - deviceSeconds) > PauseEvidenceSeconds;
        return fits ? (long)periods : 0;
    }

    /// <summary>A pause for which no whole periods are added yet. The three times are those of the last frame before it.</summary>
    private sealed class Pause(DateTimeOffset hostTime, long hostTimestamp, DateTime deviceTime)
    {
        public DateTimeOffset HostTime { get; } = hostTime;
        public long HostTimestamp { get; } = hostTimestamp;
        public DateTime DeviceTime { get; } = deviceTime;

        /// <summary>The monotonic host stamp of the last look at the delivery.</summary>
        public long CheckedAt { get; set; }

        /// <summary>By how much the device time was behind the host time at that look, in seconds.</summary>
        public double MissingAtCheck { get; set; }
    }

    /// <summary>
    /// Internal state tracking for a single device.
    /// </summary>
    private sealed class DeviceTimestampState
    {
        public readonly Lock SyncLock = new();
        public DateTime Anchor;

        /// <summary>The time given to the first frame. Unlike <see cref="Anchor"/>, it never moves.</summary>
        public DateTime SessionStart;

        /// <summary>The host's wall clock (UTC) when the first frame was processed.</summary>
        public DateTimeOffset HostSessionStart;
        public uint FrequencyHz;
        // The product with TicksPerSecond exceeds 64 bits after about six hours at 42 MHz.
        public Int128 ElapsedCycles;
        public DateTime PreviousSystemTimestamp;
        public uint PreviousDeviceTimestamp;

        /// <summary>
        /// The monotonic host stamp (<see cref="TimeProvider.GetTimestamp"/>) taken when the
        /// previous frame was processed.
        /// </summary>
        public long PreviousHostTimestamp;

        /// <summary>The host's wall clock (UTC) when the previous frame was processed.</summary>
        public DateTimeOffset PreviousHostTime;

        /// <summary>See <see cref="MissedPeriods"/>.</summary>
        public Pause? Pause;
        public bool HasPreviousTimestamp;
    }
}
