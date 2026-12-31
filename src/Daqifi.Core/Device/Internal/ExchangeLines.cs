using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// The lines that arrive during one text exchange, and which of them can be an answer to it.
/// <see cref="TextExchangeEngine"/> decides how long to listen; this class decides what was heard.
/// </summary>
/// <remarks>
/// <para>
/// Lines are added on the device's reader thread and read by the exchange, so every touch of them goes
/// through one gate. Ending the capture is not enough on its own: the reader frames a batch under its
/// buffer lock and delivers it afterwards, so a line framed just before the capture ended can still be
/// handed over while the result is being projected. Without the gate that throws "collection was
/// modified" out of an exchange that had otherwise succeeded. Nothing calls out of the engine, and
/// nothing awaits, with the gate held: the reader thread has to be able to take it.
/// </para>
/// <para>
/// Two boundaries tell the lines apart. <see cref="MarkOpening"/> is taken before the exchange sends
/// anything: a line before it is a late reply to an EARLIER command, or line noise, and is dropped.
/// <see cref="MarkSent"/> is taken when the setup action has queued its commands, and applies to blank
/// lines and to the terminator only; see <see cref="ArrivedBeforeSend"/>.
/// </para>
/// </remarks>
internal sealed class ExchangeLines
{
    private readonly ITextExchangeHost _host;
    private readonly object _gate = new();
    private readonly List<Line> _lines = [];

    /// <summary>
    /// How the exchange learns that a line arrived, instead of asking every 50ms. Registered and taken
    /// under the gate, which is what makes the handshake lossless: a line that lands between the
    /// exchange's last look and its next wait completes that wait rather than being missed by it.
    /// </summary>
    /// <remarks>
    /// Deliberately a TaskCompletionSource rather than a SemaphoreSlim: the signal is raised on the
    /// device's reader thread, which outlives this exchange — it runs for the whole connection. A
    /// semaphore would have to be disposed while that thread might still signal it; a TCS never needs
    /// disposing and TrySetResult on a stale one is a no-op.
    /// <para>
    /// RunContinuationsAsynchronously matters as much: without it the reader thread would run the
    /// exchange's continuation itself, i.e. resume the exchange on the one thread that reads the wire,
    /// and nothing — no reply line, no stream frame — would be read until the exchange next yielded.
    /// </para>
    /// </remarks>
    private TaskCompletionSource<bool>? _waiter;

    /// <summary>
    /// How many reads have left part of a line unframed: the device is still sending a line that has not
    /// ended yet (issue #977). Only the change matters, never the number.
    /// </summary>
    private int _lineProgress;

    /// <summary>How many lines were already in flight when the exchange opened.</summary>
    private int _staleCount;

    /// <summary>How many lines had been collected when the setup action finished sending (issue #553).</summary>
    private int _sentCount;

    /// <summary>
    /// What the outbound writer looked like when the exchange opened, or <c>null</c> on a device that
    /// cannot say (issue #593).
    /// </summary>
    private OutboundWriterSample? _writerAtOpening;

    internal ExchangeLines(ITextExchangeHost host) => _host = host;

    /// <summary>A collected line, and what the outbound writer looked like when it was framed.</summary>
    /// <param name="Text">The line, without its ending.</param>
    /// <param name="WriterAtArrival">
    /// Read at arrival because it is a fact that is gone a moment later, and it is what lets the
    /// projection recognise a line that reached the wire before the exchange's command did (issue #593).
    /// </param>
    private readonly record struct Line(string Text, OutboundWriterSample? WriterAtArrival);

    /// <summary>How much has arrived so far. Two equal values mean that nothing arrived between them.</summary>
    /// <param name="Lines">The complete lines, blank ones included.</param>
    /// <param name="LineProgress">Changes when more of an unfinished line arrives.</param>
    internal readonly record struct Arrivals(int Lines, int LineProgress);

    /// <summary>What has arrived so far.</summary>
    internal Arrivals Arrived
    {
        get
        {
            lock (_gate)
            {
                return new Arrivals(_lines.Count, _lineProgress);
            }
        }
    }

    /// <summary>
    /// Adds a line. Called on the device's reader thread, outside its buffer lock, once per line the
    /// reader frames for the exchange — blank lines included. The framing itself (bare LF as well as
    /// CRLF, blanks kept as evidence of an answer) is DeviceWireParser's, and its remarks say why each
    /// setting exists (issue #538).
    /// </summary>
    internal void Add(string text)
    {
        // Sampling costs nothing and delays nothing — deliberately unlike the drain that #593 rules out.
        var line = new Line(text, _host.SampleOutboundWriter());
        TaskCompletionSource<bool>? waiter;
        lock (_gate)
        {
            _lines.Add(line);
            waiter = TakeWaiter();
        }

        // Completed outside the lock: the continuation is queued rather than run here, but keeping the
        // gate while releasing it would still let the exchange's own reads contend with this thread.
        waiter?.TrySetResult(true);
    }

    /// <summary>
    /// Notes that more of an unfinished line arrived (issue #977). Called on the device's reader thread,
    /// INSIDE its buffer lock, so it is cheap and does not block. The exchange restarts its quiet window
    /// on it: whole lines alone cannot show that a long line is still arriving, and a capability document
    /// is one line of ~8.5 KB.
    /// </summary>
    internal void AddProgress()
    {
        TaskCompletionSource<bool>? waiter;
        lock (_gate)
        {
            _lineProgress++;
            waiter = TakeWaiter();
        }

        waiter?.TrySetResult(true);
    }

    /// <summary>Takes the waiter to complete. Only with the gate held.</summary>
    private TaskCompletionSource<bool>? TakeWaiter()
    {
        var waiter = _waiter;
        _waiter = null;
        return waiter;
    }

    /// <summary>A task that completes when something arrives that <paramref name="seen"/> does not count.</summary>
    internal Task WaitForMoreThan(Arrivals seen)
    {
        lock (_gate)
        {
            if (_lines.Count > seen.Lines || _lineProgress != seen.LineProgress)
            {
                return Task.CompletedTask;
            }

            _waiter ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            return _waiter.Task;
        }
    }

    /// <summary>
    /// Marks the boundary between "already in flight" and "answers to this exchange". To be called before
    /// the exchange sends anything.
    /// </summary>
    /// <remarks>
    /// Position matters as much as content: a caller that keys off response content — e.g. the SD
    /// listing's end-of-listing terminator (#396) — would otherwise accept a stale line as proof that the
    /// device answered a query it never even received, and report a complete listing for a device that has
    /// gone silent.
    /// </remarks>
    /// <returns>How many lines arrived before the boundary.</returns>
    internal int MarkOpening()
    {
        _staleCount = Arrived.Lines;

        // A line stamped with no more started writes than this was parsed before any command of this
        // exchange had begun going out. A line count cannot say that, because the setup action returns
        // when the command is *queued*, not when it is written (issue #593).
        _writerAtOpening = _host.SampleOutboundWriter();
        return _staleCount;
    }

    /// <summary>
    /// Marks the point where the setup action has queued its commands, to catch a blank line that arrived
    /// after <see cref="MarkOpening"/> but before the command went out (issue #553).
    /// </summary>
    /// <remarks>
    /// <para>
    /// To be called directly after the setup action, and it must never be moved later — in particular not
    /// after also draining the outbound queue to wait for the write to physically land (the setup action
    /// only guarantees the command was enqueued to MessageProducer, not written yet). That stricter
    /// boundary looks like a tightening and is in fact an inversion: measured on a real Nq1, the device
    /// answers roughly 6ms after the write, faster than the drain's own 10ms poll tick, so draining first
    /// lands the device's genuine terminator on the far side of this boundary and it is discarded as stale.
    /// SYSTem:LOG? then reports "the device did not answer" for a device that answered on time, 10/10 runs.
    /// What makes this boundary safe is not precision about when the write landed — it is being strictly
    /// earlier than any reply can physically exist. See #593, which records that argument in full.
    /// </para>
    /// <para>
    /// The window that leaves — queued but not yet written — is closed without moving this boundary at
    /// all, by the writer sample each line carries. Asking a line what the writer was doing when it arrived
    /// answers the same question a later boundary was meant to answer, without making any reply wait.
    /// </para>
    /// <para>
    /// The ~2-2.5x slowdown a drain also showed on the bench was the engine, not the device (#592). With
    /// that fixed a drain costs nothing (1058ms vs 1056ms) — it is still wrong, for the reason above.
    /// </para>
    /// </remarks>
    internal void MarkSent() => _sentCount = Arrived.Lines;

    /// <summary>
    /// Whether a line can be proved not to answer this exchange, because the device had not been asked yet:
    /// it was already collected when the setup action finished queueing the command (issue #553), or it
    /// arrived while a command was queued behind a writer that had not written anything for this exchange
    /// yet (issue #593).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The two rules are complementary rather than nested: the line count catches a line that beat the setup
    /// action's return, the writer sample one that beat the queued command onto the wire. Neither is a wait,
    /// and neither moves the boundary the exchange's safety rests on.
    /// </para>
    /// <para>
    /// Both halves of the writer sample are load-bearing. A write count that has not moved is not on its own
    /// evidence that nothing was asked: a setup action that sends by another route, or sends nothing at all
    /// and expects the device to be mid-dump already, leaves it exactly as still. Requiring work to be
    /// outstanding as well narrows the rule to something handed to the writer and not yet written. A device
    /// whose writer cannot be sampled falls back to the line-count rule alone.
    /// </para>
    /// <para>
    /// A content line in the result is deliberately subject to neither rule, so a genuinely fast reply is
    /// never at risk (the decision recorded in #553). The terminator check may ask it of a content line
    /// (#667 item 4): declining there only leaves the exchange waiting as long as it used to.
    /// </para>
    /// </remarks>
    private bool ArrivedBeforeSend(int index) =>
        index < _sentCount
        || (_writerAtOpening is { } opening
            && _lines[index].WriterAtArrival is { HasWorkOutstanding: true } arrival
            && arrival.StartedWrites <= opening.StartedWrites);

    /// <summary>
    /// Whether the line is a blank that came before the command did. A blank only ever means "end of dump",
    /// and there is nothing for it to terminate yet.
    /// </summary>
    private bool IsPreSendBlank(int index) => _lines[index].Text.Length == 0 && ArrivedBeforeSend(index);

    /// <summary>
    /// The texts of the lines from <paramref name="from"/> to before <paramref name="to"/> that came after
    /// the opening boundary and pass <paramref name="include"/>, which is asked with the gate held.
    /// </summary>
    private List<string> TextsAfterOpening(Func<int, bool> include, int from = 0, int to = int.MaxValue)
    {
        var texts = new List<string>();
        lock (_gate)
        {
            for (var i = Math.Max(from, _staleCount); i < Math.Min(to, _lines.Count); i++)
            {
                if (include(i))
                {
                    texts.Add(_lines[i].Text);
                }
            }
        }

        return texts;
    }

    /// <summary>Whether a line arrived that the result will keep as evidence that the device answered.</summary>
    /// <remarks>
    /// Not the same as "the count went up": a pre-send blank bumps the count but is discarded later, and
    /// treating it as evidence would flip the exchange into its short completion window before the real
    /// response has a chance to arrive. So would a late reply to an earlier question; the host knows those.
    /// </remarks>
    internal bool HasAnswer() => TextsAfterOpening(i => !IsPreSendBlank(i)).Exists(line => !_host.IsLateReply(line));

    /// <summary>
    /// Whether a line from <paramref name="from"/> to before <paramref name="to"/> is the reply that ends
    /// this exchange — the answer to a query the setup action sent last precisely so the exchange would have
    /// something to finish on (issue #667 item 4). Without this, such an exchange sits out its whole
    /// completion window after the terminator has already arrived: 500ms on every connect.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The host decides, and answers no unless the exchange opted in, which only the connect-time exchanges
    /// and the identity check do. The SD listing and the confirming commands send the same terminator and do
    /// NOT opt in; DaqifiDevice.EndExchangesOn records why.
    /// </para>
    /// <para>
    /// A terminator-shaped line that arrived before this exchange sent anything is a leftover from an EARLIER
    /// exchange -- the case TrySplitAtSdListTerminator scans from the end for, whose comment records that
    /// stopping at the first match reports an empty card. Such a line is skipped here, so it cannot end the
    /// exchange, and the result still holds it: this decides only when to stop listening.
    /// </para>
    /// <para>
    /// What that cannot catch is a stale reply the device only emits AFTER this exchange's commands have
    /// begun going out: nothing in the line tells it from ours. The host does that, by counting the replies
    /// the connection still owes (issue #1263), so it is asked about every line, and about each only once.
    /// </para>
    /// </remarks>
    internal bool HasTerminator(int from, int to)
    {
        var canComeEarly = _host.TerminatorCanComeEarly;
        return TextsAfterOpening(i => _lines[i].Text.Length > 0 && (canComeEarly || !ArrivedBeforeSend(i)), from, to)
            .Exists(_host.IsExchangeTerminatorReply);
    }

    /// <summary>The lines that answer the exchange.</summary>
    /// <param name="keepBlankLines">
    /// Whether the caller wants to see the firmware's end-of-dump blank line. SYSTem:LOG? terminates its dump
    /// with one unconditionally, so its presence is the difference between "the device answered and its log
    /// is empty" and "the device did not answer at all" (issue #543). Every other caller parses content and
    /// has never seen a blank line (#538): for them a blank is evidence for the wait and nothing more.
    /// </param>
    internal List<string> Answer(bool keepBlankLines) =>
        TextsAfterOpening(i => keepBlankLines ? !IsPreSendBlank(i) : _lines[i].Text.Length > 0);
}
