namespace Daqifi.Core.Device.Internal;

/// <summary>
/// The reply after which a text exchange has everything it asked for, so that it need not wait out
/// its quiet window. See <see cref="DaqifiDevice.EndExchangesOn"/>.
/// </summary>
internal enum FinalReply
{
    /// <summary>The exchange waits out its window, whatever arrives.</summary>
    None,

    /// <summary>The reply to <c>*IDN?</c>.</summary>
    Identification,

    /// <summary>
    /// The reply to a <c>*IDN?</c> that went out behind a question. It counts only when no earlier one can
    /// still come in, because that one could come ahead of the answer.
    /// </summary>
    IdentificationBehindAnswer,

    /// <summary>
    /// None, as <see cref="None"/>. But a reply to <c>*IDN?</c> answers an earlier question, so the exchange
    /// still waits for its first line.
    /// </summary>
    NoneButIdentificationIsLate,

    /// <summary>The <c>&lt;code&gt;,"&lt;message&gt;"</c> reply to <c>SYSTem:ERRor?</c>.</summary>
    ErrorQueueEntry,

    /// <summary>The bare <c>0</c> or <c>1</c> that answers <c>SYSTem:STORage:SD:ENAble?</c>.</summary>
    SdState,

    /// <summary>The answer to <c>ScpiMessageProducer.GetStreamState</c>, or the start of one that a frame has cut.</summary>
    StreamState,

    /// <summary>
    /// None, as <see cref="None"/>. But the question is whether the device streams, so frames can come in ahead
    /// of the answer and around it. They are no part of it, and no sign that it has begun.
    /// </summary>
    NoneAmongFrames,

    /// <summary>
    /// None, as <see cref="None"/>. But the question is only whether the device sends anything, so a late answer to
    /// an earlier question counts too.
    /// </summary>
    NoneAndAnyLineCounts,
}
