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

    /// <summary>The <c>&lt;code&gt;,"&lt;message&gt;"</c> reply to <c>SYSTem:ERRor?</c>.</summary>
    ErrorQueueEntry,

    /// <summary>The bare <c>0</c> or <c>1</c> that answers <c>SYSTem:STORage:SD:ENAble?</c>.</summary>
    SdState,

    /// <summary>
    /// A bare number, or bytes of a stream frame. For a question of
    /// <see cref="DaqifiStreamingDevice.GetStreamOwnerAsync"/> on a connection that is not initialized.
    /// </summary>
    NumberOrFrame,
}
