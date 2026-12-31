using System;
using System.Text.RegularExpressions;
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
/// Only questions known to have exactly one reply of a known kind are counted. Anything else could be
/// answered in either shape, so after it no reply of either kind counts as the last on this connection.
/// </para>
/// <para>
/// Questions are recorded from any thread, before they are written. Replies are recorded only by the
/// one exchange that holds the device, so between its read and its write the counts can only grow.
/// </para>
/// </remarks>
internal sealed partial class ReplyLedger
{
    private int _errorQueueReplies;
    private int _sdStateReplies;
    private int _identificationReplies;
    private int _streamStateReplies;
    private int _questionsSent;
    private volatile bool _answerCanComeLate;
    private volatile bool _errorQueueRepliesAmbiguous;
    private volatile bool _sdStateRepliesAmbiguous;

    /// <summary>
    /// The queries that pop one error-queue entry, in every spelling the firmware takes. Not
    /// <c>SYSTem:ERRor:COUNt?</c>, which is answered with a bare number.
    /// </summary>
    [GeneratedRegex(@"\A:?SYST(EM)?:ERR(OR)?(:NEXT)?\?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ErrorQueueQuestion();

    /// <summary>Records what a command makes the device owe. Call it before the command is written.</summary>
    internal void RecordSent(string command)
    {
        command = command.Trim();
        if (command.Contains('?', StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _questionsSent);
        }

        if (command == ScpiMessageProducer.GetStreamState.Data)
        {
            // A frame can cut the answer, and then a part of it can be a bare number.
            Interlocked.Increment(ref _streamStateReplies);
            _sdStateRepliesAmbiguous = true;
            return;
        }

        if (string.Equals(command, ScpiMessageProducer.GetDeviceIdentity.Data, StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref _identificationReplies);
        }

        if (!command.Contains('?', StringComparison.Ordinal))
        {
            // Only a question is answered with a number or a queue entry, except that a file the
            // device sends from its card can hold any line (SYSTem:STORage:SD:GET).
            if (command.Contains(":GET", StringComparison.OrdinalIgnoreCase))
            {
                RecordUnknown();
            }
        }
        else if (string.Equals(command, ScpiMessageProducer.GetStorageSdEnabled.Data, StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _sdStateReplies);
        }
        else if (ErrorQueueQuestion().IsMatch(command))
        {
            Interlocked.Increment(ref _errorQueueReplies);
        }
        else if (IsAskedByEveryConnection(command))
        {
            _sdStateRepliesAmbiguous = true;
        }
        else
        {
            RecordUnknown();
        }
    }

    /// <summary>Records that something was sent that could be answered with anything.</summary>
    internal void RecordUnknown()
    {
        _sdStateRepliesAmbiguous = true;
        _errorQueueRepliesAmbiguous = true;
    }

    /// <summary>
    /// The questions Core asks on its own while it connects or keeps a connection alive. None has a
    /// reply that looks like an error-queue entry, so a reconnect still ends its setup on the reply.
    /// </summary>
    private static bool IsAskedByEveryConnection(string command) =>
        command == ScpiMessageProducer.GetDeviceInfo.Data
        || command == ScpiMessageProducer.GetDeviceIdentity.Data
        || command == ScpiMessageProducer.GetCapabilitiesApiVersion.Data
        || command == ScpiMessageProducer.GetCapabilitiesJson.Data
        || command == ScpiMessageProducer.GetStoredSampleRate.Data
        || command == ScpiMessageProducer.GetDeviceEcho.Data
        || command.StartsWith(ScpiMessageProducer.PwmChannelEnabledQuery, StringComparison.Ordinal);

    /// <summary>
    /// Records an error-queue reply, and answers whether it was certainly the last one owed.
    /// </summary>
    internal bool SettleErrorQueueReply() => Settle(ref _errorQueueReplies) && !_errorQueueRepliesAmbiguous;

    /// <summary>
    /// Records a bare <c>0</c> or <c>1</c>, and answers whether it was certainly the last SD state owed.
    /// Never, once anything but the error queue was asked too: many questions are answered so.
    /// </summary>
    internal bool SettleSdStateReply() => Settle(ref _sdStateReplies) && !_sdStateRepliesAmbiguous;

    /// <summary>How many questions of any kind went out on this connection. Only a change of it matters.</summary>
    internal int QuestionsSent => Volatile.Read(ref _questionsSent);

    /// <summary>
    /// Whether an exchange ended without the answer to its question, so that the answer can still come in and
    /// look like the answer to the next one.
    /// </summary>
    internal bool AnswerCanComeLate => _answerCanComeLate;

    /// <summary>Records that an exchange asked something and ended without an answer.</summary>
    internal void RecordUnanswered() => _answerCanComeLate = true;

    /// <summary>Records that the device has answered or lost everything that exchanges asked before.</summary>
    internal void ForgetUnanswered() => _answerCanComeLate = false;

    /// <summary>
    /// The most <c>*IDN?</c> replies that can still come in. A lost one counts until
    /// <see cref="ForgetIdentificationReplies"/>.
    /// </summary>
    internal int IdentificationRepliesOwed => Volatile.Read(ref _identificationReplies);

    /// <summary>
    /// Records that no <c>*IDN?</c> reply can still come in, because the device has answered a question
    /// that went out after the last one. The caller has to hold the device.
    /// </summary>
    internal void ForgetIdentificationReplies() => Volatile.Write(ref _identificationReplies, 0);

    /// <summary>Records a reply to <c>*IDN?</c>, and answers whether it was the last one owed.</summary>
    internal bool SettleIdentificationReply() => Settle(ref _identificationReplies);

    /// <summary>
    /// Whether an answer to <see cref="ScpiMessageProducer.GetStreamState"/> can still come in. It would
    /// say what the device did at an earlier time.
    /// </summary>
    internal bool OwesStreamState => Volatile.Read(ref _streamStateReplies) > 0;

    /// <summary>As <see cref="ForgetIdentificationReplies"/>, for the answers about the stream.</summary>
    internal void ForgetStreamStateReplies() => Volatile.Write(ref _streamStateReplies, 0);

    /// <summary>Records an answer about the stream, whole or cut by a frame.</summary>
    internal void SettleStreamStateReply() => Settle(ref _streamStateReplies);

    private static bool Settle(ref int owed) =>
        Volatile.Read(ref owed) > 0 && Interlocked.Decrement(ref owed) == 0;
}
