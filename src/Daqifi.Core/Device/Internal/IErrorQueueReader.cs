namespace Daqifi.Core.Device.Internal;

/// <summary>
/// A device that can read one entry of its SCPI error queue, and so tell whether its console
/// still answers.
/// </summary>
/// <remarks>
/// <para>
/// The WiFi module update needs both answers to confirm the USB-to-WINC bridge instead of waiting
/// a fixed time (#879). The code read right after <c>LAN:APPLY</c> says whether the firmware took
/// the apply (<c>-200</c> means it refused it), and a query that gets no answer at all means the
/// console has gone quiet, which is the only sign the bridge is up: transparent mode bypasses the
/// SCPI console.
/// </para>
/// <para>
/// <see cref="DaqifiDevice"/> implements this explicitly, so it widens nothing on the public API,
/// the same arrangement <see cref="ISerialPortNamed"/> uses. A device that does not implement it
/// gets the update's fixed-wait fallback.
/// </para>
/// </remarks>
internal interface IErrorQueueReader
{
    /// <summary>
    /// Sends <c>SYSTem:ERRor?</c> and returns the code of the entry it pops: <c>0</c> for an
    /// empty queue, <c>-200</c> for an execution error, and so on.
    /// </summary>
    /// <param name="responseTimeout">How long to wait for the reply.</param>
    /// <param name="cancellationToken">A cancellation token to observe while waiting.</param>
    /// <returns>
    /// The popped code, or <c>null</c> when nothing shaped like an error-queue reply came back
    /// within <paramref name="responseTimeout"/>. Bytes from a bridged WINC are not such a reply,
    /// so they also read as <c>null</c>.
    /// </returns>
    Task<int?> ReadErrorCodeAsync(TimeSpan responseTimeout, CancellationToken cancellationToken);
}
