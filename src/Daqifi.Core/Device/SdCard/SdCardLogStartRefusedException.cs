using System;
using System.Collections.Generic;
using System.Globalization;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Thrown when the device refused to start an SD card log: it queued a SCPI error for the start
/// sequence, so nothing is being recorded.
/// </summary>
/// <remarks>
/// <para>
/// The device does not answer the commands that start a log, so a refusal used to go unseen and
/// the start reported success while the card recorded nothing (issue #1086). Core now reads the
/// device's error queue ahead of the start, which is then not sent, and once the start has gone
/// out; any entry there fails the start. Core
/// then sends the same commands a stop sends, so the device is left as it was before the start
/// and <see cref="DaqifiStreamingDevice.IsLoggingToSdCard"/> stays <c>false</c>.
/// </para>
/// <para>
/// The device reports the reason in its system log (<c>SYSTem:LOG?</c>), not in the error code,
/// which is usually <c>-200,"Execution error"</c>. The usual reasons are: no card, or a card that
/// is not ready; a sample rate the card cannot take with the channels enabled; no channel
/// enabled; and, from the firmware that added SD file manifests (daqifi-nyquist-firmware#1124),
/// a log file name that is already on the card, which that firmware does not overwrite, or one
/// whose manifest (<c>&lt;name&gt;.mfst</c>) is still there although the recording is not.
/// </para>
/// <para>
/// <see cref="DaqifiDeviceException.RawDeviceResponse"/> holds every entry read from the queue
/// ahead of the start or after it, oldest first, and <see cref="SdCardOperationException.LastScpiError"/> the
/// newest of them. Core empties the queue before the start (stopping a live stream first), so
/// they come from the start. Only when the device twice failed to answer that first read can an
/// entry left from an earlier command be among them; the start is refused all the same, since a
/// start that may have failed is not reported as a recording.
/// </para>
/// </remarks>
public class SdCardLogStartRefusedException : SdCardOperationException
{
    /// <summary>
    /// Gets the name of the log file the start asked for.
    /// </summary>
    public string FileName { get; }

    /// <summary>
    /// Gets the file on the card that the log would have replaced, when Core found it itself and sent no
    /// start (firmware before 3.10.0), or <c>null</c> when the device refused the start.
    /// </summary>
    /// <remarks>
    /// It can be a later file of a split log: <c>test.bin</c> goes on in <c>test-1.bin</c> when it gets
    /// too large, and would replace that one then.
    /// </remarks>
    public string? ExistingFile { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="SdCardLogStartRefusedException"/> class.
    /// </summary>
    /// <param name="fileName">The name of the log file the start asked for.</param>
    /// <param name="queuedErrors">The error-queue entries read ahead of the start or after it, oldest first.</param>
    public SdCardLogStartRefusedException(string fileName, IReadOnlyList<string> queuedErrors)
        : base(
            string.Empty,
            queuedErrors ?? throw new ArgumentNullException(nameof(queuedErrors)),
            queuedErrors.Count > 0 ? queuedErrors[^1] : null)
    {
        FileName = fileName ?? throw new ArgumentNullException(nameof(fileName));
    }

    /// <summary>A start that Core refused, because the log would replace a file on the card.</summary>
    internal SdCardLogStartRefusedException(string fileName, string existingFile)
        : this(fileName, Array.Empty<string>())
    {
        ExistingFile = existingFile;
    }

    /// <inheritdoc />
    public override string Message => ExistingFile is { } file
        ? $"'{file}' is already on the SD card, and a log with the name '{FileName}' would replace it, so the log was " +
          "not started. Use another name, or ask for the file to be replaced."
        : string.Format(
        CultureInfo.InvariantCulture,
        "The device refused to start the SD card log '{0}' ({1}), so nothing is being recorded. " +
        "The device's system log (SYSTem:LOG?) says why: for example no card, a sample rate the " +
        "card cannot take, or a file name that is already on the card, itself or as a leftover '.mfst' manifest.",
        FileName,
        LastScpiError ?? "no error code");
}
