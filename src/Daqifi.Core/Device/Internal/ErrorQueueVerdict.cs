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
/// reads the answer in a way that gives the same result on both firmware behaviours: the bare
/// <c>&lt;code&gt;,"&lt;text&gt;"</c> reply to the query is read by its shape wherever it sits in
/// the response, so leftover text from an earlier command arriving ahead of it does not matter,
/// and it decides the outcome whenever it is present, even over a volunteered <c>**ERROR</c> line
/// (which can arrive late from an earlier command). Only when no usable reply arrived is a
/// volunteered line with a non-zero (or unreadable) code honoured as a refusal.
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
        // The queue reply is authoritative: the drain left the queue empty, so the entry it pops is
        // this command's own. It is read first, so a volunteered **ERROR line that arrived late from
        // an earlier command cannot overrule a current "no error" (and a stale "no error" ahead of
        // a current refusal cannot hide it, because the LAST reply is the one that counts).
        var reply = lines.LastOrDefault(ScpiResponseClassifier.IsSystemErrorReplyLine)?.Trim();
        if (reply != null && ScpiResponseClassifier.TryParseSystemErrorReplyCode(reply, out var code))
        {
            return code == 0
                ? new ErrorQueueVerdict(true, null, null)
                : new ErrorQueueVerdict(true, code, reply);
        }

        // No usable queue reply. The volunteered line is the only verdict left, and is used only
        // here, while the firmware still prints one.
        var volunteered = ScpiResponseClassifier.GetLastScpiErrorLine(lines);
        if (volunteered == null)
        {
            // Nothing the device said decides the outcome: it is unknown, not a success.
            return new ErrorQueueVerdict(false, null, null);
        }

        if (!ScpiResponseClassifier.TryExtractErrorCode(volunteered, out var volunteeredCode))
        {
            // A refusal whose code cannot be read is still a refusal.
            return new ErrorQueueVerdict(true, null, volunteered);
        }

        // Code 0 is "no error", whatever shape it arrived in.
        return volunteeredCode == 0
            ? new ErrorQueueVerdict(true, null, null)
            : new ErrorQueueVerdict(true, volunteeredCode, volunteered);
    }

    /// <summary>
    /// <see cref="Read"/>, for an exchange whose pre-send drain may have stopped before the queue
    /// was empty.
    /// </summary>
    /// <remarks>
    /// After a drain that stopped early (a lost reply, or its cap), a refusal in the queue reply
    /// may be an older entry rather than this command's, so it is not used. What the command
    /// volunteered alongside it still counts, because a volunteered line arrives with the command
    /// that caused it: the verdict is then read from the exchange without its queue replies.
    /// After a drain that emptied the queue this is exactly <see cref="Read"/>.
    /// </remarks>
    /// <param name="lines">Every line the exchange returned, in arrival order.</param>
    /// <param name="queueWasEmptied">Whether the drain before the command read the queue down to empty.</param>
    internal static ErrorQueueVerdict ReadAfterDrain(IReadOnlyList<string> lines, bool queueWasEmptied)
    {
        var verdict = Read(lines);
        if (queueWasEmptied || !verdict.IsRefusal || !ScpiResponseClassifier.IsSystemErrorReplyLine(verdict.ErrorLine!))
        {
            return verdict;
        }

        return Read(lines.Where(line => !ScpiResponseClassifier.IsSystemErrorReplyLine(line)).ToList());
    }
}
