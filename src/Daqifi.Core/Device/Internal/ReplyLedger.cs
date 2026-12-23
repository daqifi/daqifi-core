using System;
using System.Threading;
using Daqifi.Core.Communication.Producers;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// Which replies one connection still owes, so that a late reply to an earlier question is not taken
/// for the answer to the one just asked (issue #1263).
/// </summary>
/// <remarks>
/// <para>
/// SCPI replies do not say what they answer, but the device answers in order. So once as many replies
/// of a kind have arrived as questions of that kind were sent, the last one answers the last question.
/// A reply nobody saw, because it was lost or arrived while no exchange was listening, stays owed.
/// From then on no reply counts as the last, and exchanges wait out their windows.
/// </para>
/// <para>
/// Questions are recorded from any thread, before they are written. Replies are recorded only by the
/// one exchange that holds the device, so between its read and its write the counts can only grow.
/// </para>
/// </remarks>
internal sealed class ReplyLedger
{
    private int _errorQueueReplies;
    private int _sdStateReplies;
    private volatile bool _otherQuestionSent;

    /// <summary>Records what a command makes the device owe. Call it before the command is written.</summary>
    internal void RecordSent(string? command)
    {
        if (command == null || !command.Contains('?', StringComparison.Ordinal))
        {
            return;
        }

        if (string.Equals(command, ScpiMessageProducer.GetStorageSdEnabled.Data, StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _sdStateReplies);
        }
        else if (command.Contains("ERR", StringComparison.OrdinalIgnoreCase))
        {
            // In any spelling: a caller can send the short form too.
            Interlocked.Increment(ref _errorQueueReplies);
        }
        else
        {
            _otherQuestionSent = true;
        }
    }

    /// <summary>
    /// Records an error-queue reply, and answers whether it was the last one owed.
    /// </summary>
    internal bool SettleErrorQueueReply() => Settle(ref _errorQueueReplies);

    /// <summary>
    /// Records a bare <c>0</c> or <c>1</c>, and answers whether it was the last SD state owed. Never,
    /// once anything else was asked on this connection: many questions are answered with such a number.
    /// </summary>
    internal bool SettleSdStateReply() => Settle(ref _sdStateReplies) && !_otherQuestionSent;

    private static bool Settle(ref int owed) =>
        Volatile.Read(ref owed) > 0 && Interlocked.Decrement(ref owed) == 0;
}
