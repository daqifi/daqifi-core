using System;
using System.Globalization;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Thrown when an SD card file download stops making progress before the
/// <c>__END_OF_FILE__</c> marker arrives — the transport went quiet, was closed, or the
/// overall transfer deadline elapsed. <see cref="Reason"/> says which, so a caller can treat
/// a stall as an expected, retryable condition rather than a defect.
/// </summary>
public class SdCardTransferStalledException : SdCardOperationException
{
    /// <summary>
    /// Gets the name of the file whose transfer stalled.
    /// </summary>
    public string FileName { get; }

    /// <summary>
    /// Gets the number of file bytes received before the transfer stalled. A non-zero value
    /// means the transfer had started and the received prefix is a partial file.
    /// </summary>
    public long BytesReceived { get; }

    /// <summary>
    /// Gets the reason the transfer stalled.
    /// </summary>
    public SdCardTransferStallReason Reason { get; }

    /// <summary>
    /// Gets the window that elapsed without progress: the overall transfer deadline when
    /// <see cref="Reason"/> is <see cref="SdCardTransferStallReason.TransferTimeout"/>, or the
    /// inactivity window when <see cref="Reason"/> is
    /// <see cref="SdCardTransferStallReason.NoDataReceived"/> because the transport simply went
    /// silent rather than returning an empty read. <c>null</c> otherwise.
    /// </summary>
    public TimeSpan? Timeout { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="SdCardTransferStalledException"/> class.
    /// </summary>
    /// <param name="fileName">The name of the file whose transfer stalled.</param>
    /// <param name="bytesReceived">File bytes received before the stall.</param>
    /// <param name="reason">Why the transfer stalled.</param>
    /// <param name="timeout">
    /// The window that elapsed without progress — the transfer deadline for
    /// <see cref="SdCardTransferStallReason.TransferTimeout"/>, or the inactivity window for a
    /// <see cref="SdCardTransferStallReason.NoDataReceived"/> stall on a transport that goes
    /// silent instead of returning an empty read.
    /// </param>
    /// <param name="innerException">Optional inner exception.</param>
    public SdCardTransferStalledException(
        string fileName,
        long bytesReceived,
        SdCardTransferStallReason reason,
        TimeSpan? timeout = null,
        Exception? innerException = null)
        : this(
            BuildMessage(fileName, bytesReceived, reason, timeout),
            fileName,
            bytesReceived,
            reason,
            timeout,
            innerException)
    {
    }

    private SdCardTransferStalledException(
        string message,
        string fileName,
        long bytesReceived,
        SdCardTransferStallReason reason,
        TimeSpan? timeout,
        Exception? innerException)
        : base(message, Array.Empty<string>(), lastScpiError: null, innerException: innerException)
    {
        FileName = fileName ?? throw new ArgumentNullException(nameof(fileName));
        BytesReceived = bytesReceived;
        Reason = reason;
        Timeout = timeout;
    }

    /// <summary>
    /// The exception for a transfer that outlived its deadline while parked somewhere that does
    /// not observe a token, so it was given up on while still running (#399). It carries the same
    /// <see cref="Reason"/> as a timeout the transfer itself noticed, and a message that adds what
    /// that case does not need: the transfer still holds the transport until a reconnect.
    /// </summary>
    internal static SdCardTransferStalledException ForAbandonedTransfer(
        string fileName,
        long bytesReceived,
        TimeSpan deadline) =>
        new(
            string.Format(
                CultureInfo.InvariantCulture,
                "SD card download of '{0}' did not complete within {1:0.#}s and was abandoned after "
                + "receiving {2} bytes. The device's SD subsystem is not responding; reconnect (or "
                + "power-cycle) before retrying.",
                fileName,
                deadline.TotalSeconds,
                bytesReceived),
            fileName,
            bytesReceived,
            SdCardTransferStallReason.TransferTimeout,
            deadline,
            innerException: null);

    /// <summary>
    /// The exception for a download whose device connection ended while it ran (#1102): either
    /// given up on after a short grace, like a transfer that outlived its deadline, or ended by a
    /// read the link's loss failed, which is then <paramref name="innerException"/>. Nothing more
    /// of the file can arrive; <see cref="Reason"/> is
    /// <see cref="SdCardTransferStallReason.TransportClosed"/>, since retrying on the same
    /// connection cannot succeed.
    /// </summary>
    internal static SdCardTransferStalledException ForLostConnection(
        string fileName,
        long bytesReceived,
        Exception? innerException = null) =>
        new(
            string.Format(
                CultureInfo.InvariantCulture,
                "The connection to the device ended during the SD card download of '{0}', after "
                + "receiving {1} bytes. Reconnect before retrying.",
                fileName,
                bytesReceived),
            fileName,
            bytesReceived,
            SdCardTransferStallReason.TransportClosed,
            timeout: null,
            innerException);

    private static string BuildMessage(
        string fileName,
        long bytesReceived,
        SdCardTransferStallReason reason,
        TimeSpan? timeout)
    {
        var received = string.Format(
            CultureInfo.InvariantCulture,
            "Received {0} bytes before the transfer stalled.",
            bytesReceived);

        return reason switch
        {
            SdCardTransferStallReason.TransportClosed =>
                $"The transport stream for SD card file '{fileName}' closed before the EOF marker " +
                $"arrived. {received}",
            SdCardTransferStallReason.TransferTimeout =>
                string.Format(
                    CultureInfo.InvariantCulture,
                    "SD card file download of '{0}' timed out after {1:F0} seconds without receiving " +
                    "the EOF marker. {2}",
                    fileName,
                    (timeout ?? TimeSpan.Zero).TotalSeconds,
                    received),
            _ when timeout.HasValue =>
                string.Format(
                    CultureInfo.InvariantCulture,
                    "No data arrived for SD card file '{0}' for {1:F0} seconds, so the transfer "
                    + "was abandoned before the EOF marker. {2} The device stopped feeding the "
                    + "transfer; retry the download.",
                    fileName,
                    timeout.Value.TotalSeconds,
                    received),
            _ =>
                $"No data arrived for SD card file '{fileName}' before the EOF marker. {received} " +
                "The transport still reports itself readable, so the read returned empty rather " +
                "than the stream having been closed; retry the download."
        };
    }
}
