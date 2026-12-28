using Daqifi.Core.Communication.Messages;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// Keeps the frame the device latched from the previous streaming session out of the current one
/// (daqifi-nyquist-firmware #533).
/// </summary>
/// <remarks>
/// <para>
/// The device holds the final frame of a stopped session in its transmit path and emits it as
/// the first frame of the next session. Its free-running tick counter is never reset, so that
/// frame arrives carrying a counter value from the session before — and left alone it prepends a
/// stale sample to the capture and anchors the new session's clock to a time that never
/// happened.
/// </para>
/// <para>
/// The counter is what tells the two apart. A latched frame sits about one sample period past
/// the last counter value seen before the session began; a genuine first frame is offset by the
/// whole stop-to-start gap. Comparisons use modular <see cref="uint"/> subtraction, so they stay
/// correct across the counter's wrap (about 86 s at the 50 MHz default tick rate).
/// </para>
/// <para>
/// Firmware from v3.6.0 on latches nothing (daqifi-nyquist-firmware #535). There the only frame
/// of the previous session that can still arrive is one that was on its way when the next session
/// began. A new session sends its first frame one sample period after the start at the earliest, so
/// no genuine frame lies closer to the last one than the pause between the two plus that period.
/// On that firmware the window ends just before that point. It cannot be the pause alone: the last
/// frame can have arrived late, and the pause is then shorter than the step to the frame behind it.
/// The window of the latch would take the first two samples of a stream at 1 Hz that is stopped and
/// started again, because they too arrive within 2.5 sample periods.
/// </para>
/// <para>
/// At a high rate many frames are on their way at once: a board sent some 20 ms of them over USB.
/// They are known by their step. Each comes exactly one period of the previous session after the
/// frame before it. The first frame of the new session cannot, because the stop and the start take
/// time too.
/// </para>
/// <para>
/// The first session of a device instance has no such counter value: the device's latched frame
/// survives a disconnect, but a freshly connected instance has seen nothing to recognize it
/// against. That session is guarded the other way round, by
/// <see cref="AdmitFirstFrameOfSession"/> — the first frame is held until the next one arrives,
/// and the gap between the two says which of them started the session. A held frame whose
/// successor is a whole stop-to-start gap away is the leftover; one whose successor is a sample
/// period away is genuine. The cost is one sample period of latency on the first sample of the
/// first session, so the caller arms it only for the firmware that needs it (issue #773).
/// </para>
/// <para>
/// This type is not thread-safe by itself. It is driven from the message-consumer thread that
/// decodes frames and re-armed from the caller thread that starts a session — the same
/// arrangement, and the same trade, as the timestamp processor and gap detector it sits beside.
/// </para>
/// </remarks>
internal sealed class StreamFrameGate
{
    /// <summary>
    /// How far past the session-start counter, measured in sample periods, a frame can sit and
    /// still be treated as belonging to the previous session.
    /// </summary>
    /// <remarks>
    /// The latched frame sits one sample period past the previous session's last frame, so the
    /// window has to clear one period with margin. Scaling it by the sample period rather than
    /// fixing it in seconds is what keeps a quick stop/start from being mistaken for a leftover:
    /// at 20 Hz the window is 125 ms, not the 2.5 s a fixed window would impose.
    /// </remarks>
    internal const double LeftoverWindowSamplePeriods = 2.5;

    /// <summary>
    /// The part of the first sample period of a new session in which a frame is still taken for one
    /// of the previous session, on firmware that latches nothing. The rest of the period allows for
    /// clocks that differ a little.
    /// </summary>
    internal const double FirstPeriodWithoutFrame = 0.9;

    /// <summary>
    /// Rate assumed when the streaming frequency is unknown, in Hz. The device's slowest rate,
    /// which makes the window its widest — the conservative choice when there is nothing better
    /// to go on.
    /// </summary>
    internal const int FallbackStreamingFrequencyHz = 1;

    /// <summary>
    /// Hard cap on discards per session, so a device whose counter behaves in a way this gate
    /// did not anticipate loses a bounded prefix of one session rather than the whole stream.
    /// </summary>
    /// <remarks>
    /// The window arithmetic already bounds discards on its own: comparisons are made against a
    /// counter reference fixed at session start, so successive frames march steadily out of the
    /// window and at most <see cref="LeftoverWindowSamplePeriods"/> of them can fall inside it.
    /// Measuring against the last frame seen instead would let a quick restart cascade — every
    /// genuine frame sitting one period from its discarded predecessor, and discarded in turn —
    /// which is the trap this cap exists to backstop.
    /// </remarks>
    internal const int MaxDiscardedFrames = 5;

    /// <summary>
    /// How long after the last frame a frame that the device sent before the new session can still
    /// be on its way. After a longer pause, firmware that latches nothing is not checked at all: a
    /// counter value close to the last one is then the counter having wrapped.
    /// </summary>
    internal static readonly TimeSpan MaxFrameTransitTime = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How far a frame can be from its place one period after the last one and still go on from it,
    /// in seconds. Firmware before 3.8.0 stamps a frame some microseconds late.
    /// </summary>
    private const double StepToleranceSeconds = 50e-6;

    /// <summary>The same as a part of the sample period, which is the smaller one at a high rate.</summary>
    private const double StepTolerancePeriods = 0.05;

    /// <summary>
    /// How far the step after a held frame can be from the sample period of the new session, as a
    /// part of it. The device rounds the period, so this is wider than for a step already seen.
    /// </summary>
    private const double NewStepTolerancePeriods = 0.1;

    private readonly TimeProvider _clock;

    /// <summary>
    /// How far past the session-start counter the device can have stamped a frame before the current
    /// session began, in ticks.
    /// </summary>
    private double _lastTickOfPreviousSession;

    /// <summary>The sample period of the session that began last, or 0 before the first one.</summary>
    private double _samplePeriodTicks;

    /// <summary>The sample period of the session before it, whose frames can still be on their way. 0 = not looked for.</summary>
    private double _previousPeriodTicks;

    private double _stepToleranceTicks;

    /// <summary>The <see cref="_clock"/> reading at which the last frame arrived.</summary>
    private long _lastFrameArrivedAt;

    /// <param name="clock">
    /// The monotonic host clock that measures the pause between two sessions.
    /// <see cref="TimeProvider.System"/> when <see langword="null"/>.
    /// </param>
    internal StreamFrameGate(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>The last frame counter value seen, or null before the first frame.</summary>
    private uint? _lastSeenDeviceTimestamp;

    private uint _sessionStartReference;

    /// <summary>What the gate still has to decide for the current session.</summary>
    private enum GateMode
    {
        /// <summary>Nothing: every frame goes straight through.</summary>
        Satisfied,

        /// <summary>Frames are judged against the counter value the session inherited.</summary>
        ValidatingAgainstReference,

        /// <summary>
        /// The session has no counter reference; its first frame is held until its successor can
        /// vouch for it (<see cref="AdmitFirstFrameOfSession"/>).
        /// </summary>
        AwaitingFirstFramePair,

        /// <summary>
        /// A frame that can be the next one of the previous session or the first one of this
        /// session is held until its successor shows which (<see cref="HoldIfAmbiguous"/>).
        /// </summary>
        AwaitingStepAfterAmbiguousFrame,
    }

    private GateMode _mode = GateMode.Satisfied;
    private int _discardedFrameCount;
    private double _leftoverWindowTicks;

    /// <summary>
    /// The first frame of a session begun without a counter reference, or an ambiguous one,
    /// withheld until its successor can vouch for it. Null whenever nothing is held.
    /// </summary>
    private DaqifiOutMessage? _heldFirstFrame;

    /// <summary>
    /// Gets a value indicating whether the gate still has something to decide. False for the
    /// overwhelming majority of frames, which lets the caller skip evaluation entirely.
    /// </summary>
    /// <remarks>
    /// This is the reference-based path only, and it is mutually exclusive with
    /// <see cref="IsAwaitingFirstFramePair"/>: a session has a counter reference or it has not.
    /// </remarks>
    public bool IsValidating => _mode == GateMode.ValidatingAgainstReference;

    /// <summary>
    /// Gets a value indicating whether frames must go to
    /// <see cref="AdmitFirstFrameOfSession"/> rather than be evaluated one at a time, because
    /// this session began with no counter reference to judge its first frame against, or because
    /// <see cref="HoldIfAmbiguous"/> holds a frame.
    /// </summary>
    public bool IsAwaitingFirstFramePair =>
        _mode is GateMode.AwaitingFirstFramePair or GateMode.AwaitingStepAfterAmbiguousFrame;

    /// <summary>
    /// Gets the number of frames discarded since the current session began.
    /// </summary>
    public int DiscardedFrameCount => _discardedFrameCount;

    /// <summary>
    /// Re-arms the gate for a streaming session that is about to begin.
    /// </summary>
    /// <param name="timestampFrequency">
    /// The device's tick frequency in Hz; zero falls back to
    /// <see cref="TimestampProcessor.DefaultTimestampFrequencyHz"/>.
    /// </param>
    /// <param name="streamingFrequencyHz">
    /// The rate the session is starting at; zero or negative falls back to
    /// <see cref="FallbackStreamingFrequencyHz"/>.
    /// </param>
    /// <param name="deviceLatchesFrames">
    /// Whether the firmware emits the last frame of a stopped session into the next one. If so, a
    /// session with a counter reference uses the whole window of
    /// <see cref="LeftoverWindowSamplePeriods"/>, and one without holds its first frame (see
    /// <see cref="AdmitFirstFrameOfSession"/>), which delays the first sample by one sample period.
    /// If not, only frames that were on their way when the session began are looked for.
    /// </param>
    public void BeginSession(
        uint timestampFrequency,
        int streamingFrequencyHz,
        bool deviceLatchesFrames)
    {
        var ticksPerSecond = timestampFrequency != 0
            ? timestampFrequency
            : TimestampProcessor.DefaultTimestampFrequencyHz;
        var rate = streamingFrequencyHz > 0 ? streamingFrequencyHz : FallbackStreamingFrequencyHz;
        var samplePeriodTicks = ticksPerSecond / (double)rate;
        _leftoverWindowTicks = LeftoverWindowSamplePeriods * samplePeriodTicks;
        var previousPeriodTicks = _samplePeriodTicks;
        _samplePeriodTicks = samplePeriodTicks;
        _previousPeriodTicks = 0;

        _discardedFrameCount = 0;
        _sessionStartReference = _lastSeenDeviceTimestamp ?? 0;

        // A frame still held when a session ends belongs to that session and is dropped with it.
        _heldFirstFrame = null;

        if (deviceLatchesFrames)
        {
            _mode = _lastSeenDeviceTimestamp is not null
                ? GateMode.ValidatingAgainstReference
                : GateMode.AwaitingFirstFramePair;
            return;
        }

        var pause = _clock.GetElapsedTime(_lastFrameArrivedAt);
        if (_lastSeenDeviceTimestamp is null || pause > MaxFrameTransitTime)
        {
            _mode = GateMode.Satisfied;
            return;
        }

        _leftoverWindowTicks = Math.Min(
            _leftoverWindowTicks,
            (pause.TotalSeconds * ticksPerSecond) + (FirstPeriodWithoutFrame * samplePeriodTicks));
        _previousPeriodTicks = previousPeriodTicks;
        _stepToleranceTicks = Math.Min(StepToleranceSeconds * ticksPerSecond, StepTolerancePeriods * previousPeriodTicks);
        _lastTickOfPreviousSession = (pause + MaxFrameTransitTime).TotalSeconds * ticksPerSecond;
        _mode = GateMode.ValidatingAgainstReference;
    }

    /// <summary>
    /// Records a frame's counter value without evaluating it. Used for frames that arrive
    /// outside a streaming session and for frames that arrive once the gate is satisfied.
    /// </summary>
    /// <remarks>
    /// Frames that arrive while no session is running matter as much as any other: the device
    /// can emit a final frame after a stop command lands, and the frame latched for the next
    /// session follows <i>that</i> one by a sample period. Leaving it out of the reference would
    /// aim the next session's window at the wrong counter value.
    /// </remarks>
    /// <param name="deviceTimestamp">The frame's raw 32-bit counter value.</param>
    public void TrackFrame(uint deviceTimestamp)
    {
        _lastSeenDeviceTimestamp = deviceTimestamp;
        _lastFrameArrivedAt = _clock.GetTimestamp();
    }

    /// <summary>
    /// Holds a frame that arrived while <see cref="IsValidating"/> is true if it can belong to
    /// either session: it goes on from the previous one, and the new one can have sent it too.
    /// </summary>
    /// <remarks>
    /// Only a faster session can have its first frame at the step of the previous one. A frame of a
    /// session that is as fast or slower comes later than that. The next frame decides: it follows
    /// at the step of the previous session, or at the shorter one of the new session.
    /// </remarks>
    /// <param name="message">The frame that just arrived.</param>
    /// <returns><c>true</c> when the frame is held, and the caller has nothing to do with it yet.</returns>
    public bool HoldIfAmbiguous(DaqifiOutMessage message)
    {
        if (_samplePeriodTicks >= _previousPeriodTicks - (2 * _stepToleranceTicks)
            || TicksSince(_sessionStartReference, message.MsgTimeStamp) < _leftoverWindowTicks
            || !GoesOnFromPreviousSession(message.MsgTimeStamp))
        {
            return false;
        }

        _heldFirstFrame = message;
        _mode = GateMode.AwaitingStepAfterAmbiguousFrame;
        TrackFrame(message.MsgTimeStamp);
        return true;
    }

    /// <summary>
    /// Decides whether a frame that arrived while <see cref="IsValidating"/> is true belongs to
    /// the previous streaming session.
    /// </summary>
    /// <param name="message">The frame that just arrived.</param>
    /// <returns>
    /// <c>true</c> when the frame is a leftover and must be dropped; <c>false</c> when it is
    /// genuine, in which case the gate steps out of the way for the rest of the session.
    /// </returns>
    public bool IsLeftoverFromPreviousSession(DaqifiOutMessage message)
    {
        var deviceTimestamp = message.MsgTimeStamp;

        if (GoesOnFromPreviousSession(deviceTimestamp)
            || (_discardedFrameCount < MaxDiscardedFrames
                && TicksSince(_sessionStartReference, deviceTimestamp) < _leftoverWindowTicks))
        {
            _discardedFrameCount++;
            TrackFrame(deviceTimestamp);
            return true;
        }

        _mode = GateMode.Satisfied;
        TrackFrame(deviceTimestamp);
        return false;
    }

    /// <summary>
    /// Whether a frame comes one period of the previous session after the last frame of that session.
    /// The cap on discards does not count here, because many frames can be on their way. The limit is
    /// the time of the device: the last of them was stamped before the start.
    /// </summary>
    private bool GoesOnFromPreviousSession(uint deviceTimestamp) =>
        _previousPeriodTicks > 0
        && _lastSeenDeviceTimestamp is { } last
        && Math.Abs(TicksSince(last, deviceTimestamp) - _previousPeriodTicks) <= _stepToleranceTicks
        && TicksSince(_sessionStartReference, deviceTimestamp) <= _lastTickOfPreviousSession;

    /// <summary>
    /// Decides what to do with a frame that arrived while <see cref="IsAwaitingFirstFramePair"/>
    /// is true — a session with no counter reference of its own.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The frame cannot be judged on arrival, so it is held and judged against the next frame.
    /// The reference-based path asks whether a frame sits within
    /// <see cref="LeftoverWindowSamplePeriods"/> of the counter value the session inherited; this
    /// one asks the same question from the other side, of the held frame and its successor. Two
    /// frames a sample period apart are both from this session. A held frame whose successor is a
    /// whole stop-to-start gap away was latched before the session began.
    /// </para>
    /// <para>
    /// Discards share <see cref="DiscardedFrameCount"/> with the reference-based path and the
    /// same <see cref="MaxDiscardedFrames"/> cap. The two never run in one session — a session
    /// either inherits a counter value or it does not — so the counter means the same thing
    /// either way: frames this session threw away.
    /// </para>
    /// </remarks>
    /// <param name="message">The frame that just arrived.</param>
    /// <param name="heldFrame">
    /// The frame that was held, for the two outcomes that have something to say about it: the
    /// frame to report dropped for <see cref="StreamFrameAdmission.DiscardHeldFrame"/>, and the
    /// frame to deliver first for
    /// <see cref="StreamFrameAdmission.ReleaseHeldFrameThenThisOne"/>. Null for
    /// <see cref="StreamFrameAdmission.Hold"/>.
    /// </param>
    /// <returns>What the caller must do with the frames.</returns>
    public StreamFrameAdmission AdmitFirstFrameOfSession(
        DaqifiOutMessage message,
        out DaqifiOutMessage? heldFrame)
    {
        var held = _heldFirstFrame;
        if (held is null)
        {
            _heldFirstFrame = message;
            TrackFrame(message.MsgTimeStamp);
            heldFrame = null;
            return StreamFrameAdmission.Hold;
        }

        heldFrame = held;
        if (_mode == GateMode.AwaitingStepAfterAmbiguousFrame)
        {
            return AdmitAfterAmbiguousFrame(held, message);
        }

        TrackFrame(message.MsgTimeStamp);

        if (_discardedFrameCount < MaxDiscardedFrames
            && TicksSince(held.MsgTimeStamp, message.MsgTimeStamp) >= _leftoverWindowTicks)
        {
            _discardedFrameCount++;
            _heldFirstFrame = message;
            return StreamFrameAdmission.DiscardHeldFrame;
        }

        _heldFirstFrame = null;
        _mode = GateMode.Satisfied;
        return StreamFrameAdmission.ReleaseHeldFrameThenThisOne;
    }

    /// <summary>Decides about the frame that <see cref="HoldIfAmbiguous"/> held, by the step to the next one.</summary>
    private StreamFrameAdmission AdmitAfterAmbiguousFrame(DaqifiOutMessage held, DaqifiOutMessage message)
    {
        var goesOn = GoesOnFromPreviousSession(message.MsgTimeStamp);
        TrackFrame(message.MsgTimeStamp);
        if (goesOn)
        {
            _discardedFrameCount++;
            _heldFirstFrame = message;
            return StreamFrameAdmission.DiscardHeldFrame;
        }

        _heldFirstFrame = null;
        _mode = GateMode.Satisfied;

        var step = TicksSince(held.MsgTimeStamp, message.MsgTimeStamp);
        if (Math.Abs(step - _samplePeriodTicks) <= NewStepTolerancePeriods * _samplePeriodTicks)
        {
            return StreamFrameAdmission.ReleaseHeldFrameThenThisOne;
        }

        // A gap: the held frame was the last one of the previous session.
        _discardedFrameCount++;
        return StreamFrameAdmission.DiscardHeldFrameAndReleaseThisOne;
    }

    /// <summary>
    /// Device ticks from <paramref name="from"/> to <paramref name="to"/>, using modular
    /// <see cref="uint"/> subtraction so the result stays correct when the counter wraps between
    /// the two.
    /// </summary>
    private static double TicksSince(uint from, uint to) => unchecked(to - from);
}
