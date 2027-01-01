using System;
using System.Threading;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Passes transfer progress on to the caller's reporter and remembers the last count and when it
/// came, so a transfer that had to be abandoned can still say how much of the file arrived, and
/// one that still gets bytes is not abandoned. Written by the transfer's thread and read by the
/// one that gives up on it.
/// </summary>
internal sealed class SdCardReceivedBytes(
    IProgress<SdCardTransferProgress>? inner, TimeProvider clock) : IProgress<SdCardTransferProgress>
{
    private long _bytes;
    private long _quietSince;

    internal long Bytes => Volatile.Read(ref _bytes);

    /// <summary>The time since the last report, or since <see cref="StartWaiting"/>.</summary>
    internal TimeSpan QuietFor => clock.GetElapsedTime(Volatile.Read(ref _quietSince));

    internal void StartWaiting() => Volatile.Write(ref _quietSince, clock.GetTimestamp());

    public void Report(SdCardTransferProgress value)
    {
        Volatile.Write(ref _bytes, value.BytesReceived);
        StartWaiting();
        inner?.Report(value);
    }
}
