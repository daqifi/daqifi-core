namespace Daqifi.Core.Device;

/// <summary>
/// Why <see cref="DaqifiStreamingDevice"/> withheld a stream frame from its consumers, reported
/// by <see cref="DaqifiStreamingDevice.StreamFrameDiscarded"/>.
/// </summary>
/// <remarks>
/// A discard identifies what Core could not safely publish. It does not determine whether
/// the device, transport or parser damaged a payload.
/// </remarks>
public enum StreamFrameDiscardReason
{
    /// <summary>
    /// The frame carried fewer analog values than the number of enabled analog channels.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Firmware up to and including 3.7.2 can emit a leading frame at stream start whose analog
    /// payload is short (daqifi-core #351, daqifi-nyquist-firmware #707). Consumers that infer
    /// channel width from the first sample would silently truncate the whole capture, so the
    /// malformed analog payload is withheld. Any digital payload in the same frame is withheld
    /// too, so the first time point of a session with analog and digital channels has both
    /// (daqifi-core #1093). The frame's timestamp still anchors the session clock.
    /// </para>
    /// <para>
    /// With both input types enabled at start, the first trigger can carry digital data and
    /// zero analog values (Nq1 firmware 3.9.1, #1175). Core counts that trigger as warmup
    /// unless it carries independent digital timestamp offsets. An intentional digital-only
    /// first trigger without offsets is indistinguishable. Subsequent digital-only triggers
    /// and sessions that start with only digital inputs are unaffected.
    /// </para>
    /// <para>
    /// How short it is depends on the enabled channel <em>mask</em>, not on how many channels
    /// are enabled, so there is no fixed shape to match against. Measured on a bench Nq1 running
    /// 3.7.2 (daqifi-core #544), the leading frame carried 1 value for mask <c>{0,1,2}</c> but 2
    /// for <c>{0,1,10}</c> — same channel count, different width — 2 for <c>{0..7}</c>, 5 for
    /// <c>{8..15}</c>, and 7 for all sixteen channels, while masks <c>{15}</c> and
    /// <c>{14,15}</c> produced no malformed frame at all. The width is deterministic per mask
    /// and independent of sample rate. A one-value frame is therefore the common case rather
    /// than the shape of the defect, and "carried fewer values than there are enabled channels"
    /// is the only test that holds across masks.
    /// </para>
    /// </remarks>
    PartialAnalogFrame,

    /// <summary>
    /// The frame belonged to the previous streaming session.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The device latches the final frame of a stopped session in its transmit path and emits it
    /// as the first frame of the next one (daqifi-nyquist-firmware #533). Its device-tick counter
    /// sits about one sample period after the last frame of the previous session rather than at
    /// the new session's start, so it would anchor the session clock to a time that never
    /// happened.
    /// </para>
    /// <para>
    /// The latch survives a disconnect, so it can also reach the first session of a connection,
    /// which has no earlier counter value to recognize it by. There the frame is recognized by
    /// the gap to the frame after it instead, which holds the first sample of that session back
    /// by one sample period. The firmware fix shipped in v3.6.0, so this happens only on a
    /// device reporting firmware below that.
    /// </para>
    /// </remarks>
    StaleLeftoverFrame,

    /// <summary>
    /// A raw ADC count was outside the board's code space, or the frame's
    /// <c>analog_in_data_mask</c> does not fit the values it describes. The packed analog payload cannot
    /// be assigned to channels reliably, so none of it is published. If a separate digital
    /// payload exists, the raw and decoded events still carry the digital data alone.
    /// </summary>
    InvalidAnalogData,

    /// <summary>
    /// A shortened live frame consumed the next frame's header. Its timestamp
    /// cannot be recovered, so the whole frame is withheld and reported with timestamp zero.
    /// </summary>
    TornFrame = 3,
}
