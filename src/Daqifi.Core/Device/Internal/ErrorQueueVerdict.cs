using System.Collections.Generic;
using System.Linq;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// The device's verdict on a command, read from a text exchange that sent the command and then
/// <c>SYSTem:ERRor?</c> (issue #991).
/// </summary>
/// <remarks>
/// <para>
/// The firmware is moving to strict SCPI (daqifi-nyquist-firmware#1274): it will stop printing
/// the <c>**ERROR: ...</c> line it now volunteers for every queued error, and the acknowledgements
/// some commands print on success. After that the error queue is the only place a refusal shows
/// up, so a caller that wants to know whether a command was accepted has to ask the queue. This
/// reads the answer in a way that gives the same result on both firmware behaviours: a
/// volunteered <c>**ERROR</c> line with a non-zero (or unreadable) code is still honoured while
/// the firmware prints one, and the bare <c>&lt;code&gt;,"&lt;text&gt;"</c> reply to the query is
/// read by its shape wherever it sits in the response, so leftover text from an earlier command
/// arriving ahead of it does not matter.
/// </para>
/// <para>
/// The queue is FIFO, so the reply only belongs to this command if the queue was empty when the
/// command went out. Callers drain it first, under the device's exclusive section, the same way
/// <see cref="DeviceAdministrationOperations"/> confirms its commands.
/// </para>
/// </remarks>
/// <param name="Answered">Whether the response held a verdict at all: a <c>SYSTem:ERRor?</c> reply
/// or a volunteered error line. <see langword="false"/> means the outcome is unknown.</param>
/// <param name="ErrorCode">The non-zero code of a refusal when one could be read; otherwise
/// <see langword="null"/>.</param>
/// <param name="ErrorLine">The line that carried the refusal; <see langword="null"/> when the
/// command was accepted or the outcome is unknown.</param>
internal readonly record struct ErrorQueueVerdict(bool Answered, int? ErrorCode, string? ErrorLine)
{
    /// <summary>Whether the device refused the command.</summary>
    public bool IsRefusal => ErrorLine != null;

    /// <summary>
    /// Reads the verdict out of the lines of an exchange that ended with <c>SYSTem:ERRor?</c>.
    /// </summary>
    /// <param name="lines">Every line the exchange returned, in arrival order.</param>
    internal static ErrorQueueVerdict Read(IReadOnlyList<string> lines)
    {
        var volunteered = ScpiResponseClassifier.GetLastScpiErrorLine(lines);
        if (volunteered != null)
        {
            if (!ScpiResponseClassifier.TryExtractErrorCode(volunteered, out var volunteeredCode))
            {
                // A refusal whose code cannot be read is still a refusal.
                return new ErrorQueueVerdict(true, null, volunteered);
            }

            if (volunteeredCode != 0)
            {
                return new ErrorQueueVerdict(true, volunteeredCode, volunteered);
            }

            // Code 0 is "no error", whatever shape it arrived in. Let the queue reply decide.
        }

        var reply = lines.LastOrDefault(ScpiResponseClassifier.IsSystemErrorReplyLine)?.Trim();
        if (reply == null)
        {
            return new ErrorQueueVerdict(volunteered != null, null, null);
        }

        if (!ScpiResponseClassifier.TryParseSystemErrorReplyCode(reply, out var code))
        {
            return new ErrorQueueVerdict(true, null, reply);
        }

        return code == 0
            ? new ErrorQueueVerdict(true, null, null)
            : new ErrorQueueVerdict(true, code, reply);
    }
}
