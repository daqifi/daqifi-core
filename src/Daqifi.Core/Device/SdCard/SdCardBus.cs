using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.Internal;
using System;
using System.Threading;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Who has the SPI bus that the LAN module and the SD card share, as far as the commands
/// that Core has sent can tell (issue #941).
/// </summary>
internal enum SdBusMode
{
    /// <summary>The default: LAN on, SD storage off, stream routed to USB.</summary>
    LanActive,

    /// <summary>A file operation (list, delete, download, space query) has the card.</summary>
    SdBorrowed,

    /// <summary>The start sequence of an SD log is going out; the device is part-way onto the card.</summary>
    LogStarting,

    /// <summary>An SD log is recording.</summary>
    Logging,

    /// <summary>The stop sequence of an SD log is going out.</summary>
    LogEnding,

    /// <summary>
    /// A format call has the card, from its claim until the device reports the format over,
    /// including the gaps between its status polls. Every other SD operation refuses.
    /// </summary>
    Formatting,

    /// <summary>
    /// A format call ended (cancelled, timed out, or a failed poll) while the device may still
    /// be formatting. The card stays claimed: the next SD operation asks the device and hands
    /// the bus back only once the format is over, otherwise it refuses.
    /// </summary>
    FormatUnfinished,
}

/// <summary>
/// The SPI bus that the SD card and the LAN module of the device share: who has it, who may take
/// it, and the commands that switch it.
/// </summary>
/// <remarks>
/// Every SD card operation asks here first. A file operation takes a lease
/// (<see cref="EnterFileOperation"/>) and borrows the bus; a log and a format claim it, and refuse
/// everything else until they give it back.
/// </remarks>
internal sealed class SdCardBus(ISdCardOperationHost host)
{
    /// <summary>
    /// The one record of the bus mode, a <see cref="SdBusMode"/> held as an <see cref="int"/>
    /// so it can be swapped atomically. Before this the mode existed only as the order of the
    /// <c>Send</c> calls, so a start sequence that was part-way through, or had stopped
    /// part-way, looked exactly like an idle device (issue #941).
    /// </summary>
    /// <remarks>
    /// Written only by <see cref="Move"/>. Besides this class, a log's start and stop in
    /// <see cref="SdCardOperations"/> and <see cref="SdCardFormatter"/> call it, each for the mode
    /// it has claimed.
    /// <para>
    /// A log start that arrives while a file operation is past its guard but not on the card is
    /// admitted, and the operation then refuses before its next command to the card
    /// (<see cref="ThrowIfHeld"/>). Remaining limit: the operation's stream stop goes out
    /// ahead of that. And <see cref="SdBusMode.SdBorrowed"/> is not something a start can be
    /// refused on: a borrow is not always handed back (a device that drops mid-operation, an
    /// abandoned download, a caller's own <see cref="SdCardOperations.PrepareSdInterface"/>), so refusing on it
    /// could refuse logging for the rest of the connection.
    /// </para>
    /// </remarks>
    private int _mode = (int)SdBusMode.LanActive;

    internal SdBusMode Mode => (SdBusMode)Volatile.Read(ref _mode);

    /// <summary>
    /// Moves the bus mode to <paramref name="to"/> only if it is <paramref name="from"/>, so a
    /// borrow or a restore never overwrites the record of a log that owns the bus. The only way
    /// the mode changes: every transition names the mode it expects to leave.
    /// </summary>
    internal bool Move(SdBusMode from, SdBusMode to) =>
        Interlocked.CompareExchange(ref _mode, (int)to, (int)from) == (int)from;

    /// <summary>
    /// Moves the bus from <see cref="SdBusMode.LanActive"/> or <see cref="SdBusMode.SdBorrowed"/>
    /// to <paramref name="claim"/>, or refuses when a log or a format already has it.
    /// </summary>
    /// <returns>The mode the bus was claimed from, for a claim that has to be given back.</returns>
    /// <exception cref="SdCardBusyException">A log or a format has the bus.</exception>
    internal SdBusMode Claim(SdBusMode claim)
    {
        while (true)
        {
            if (IsHeld())
            {
                throw new SdCardBusyException(Array.Empty<string>());
            }

            // Compare-exchange from the mode just read, so two starts racing here cannot both
            // win: the loser re-reads, finds LogStarting and is refused.
            var current = Mode;
            if (current is SdBusMode.LanActive or SdBusMode.SdBorrowed
                && Move(current, claim))
            {
                return current;
            }
        }
    }

    /// <summary>Moves the bus to <see cref="SdBusMode.LogEnding"/> for a stop.</summary>
    /// <exception cref="SdCardBusyException">An SD log start, another stop or a format has the bus.</exception>
    internal void ClaimForLogStop()
    {
        while (true)
        {
            // LogEnding too: a second stop that ran alongside the first released the bus when it
            // finished, admitting a new start while the first was still sending the commands
            // that disable storage and route the stream back to USB.
            // And a format: its stop sequence would switch SD storage off under the format and
            // take over the format's claim on the bus. No log can be running then.
            var current = Mode;
            if (current is SdBusMode.LogStarting or SdBusMode.LogEnding
                or SdBusMode.Formatting or SdBusMode.FormatUnfinished)
            {
                throw new SdCardBusyException(Array.Empty<string>());
            }

            // Re-read and retry if the mode moved since: a start or a stop that claimed the bus
            // in between must be refused, not overwritten.
            if (Move(current, SdBusMode.LogEnding))
            {
                return;
            }
        }
    }

    /// <summary>
    /// True while a log (see <see cref="IsHeldByLog"/>) or a format owns the bus. The guard
    /// every SD operation refuses on.
    /// </summary>
    internal bool IsHeld() =>
        IsHeldByLog() || Mode is SdBusMode.Formatting or SdBusMode.FormatUnfinished;

    /// <summary>
    /// True while an SD log owns the bus: starting, recording or stopping. Every other SD
    /// operation refuses in that case, because each of them ends by switching SD storage off
    /// and the LAN back on — which during the start sequence left a "successful" log with
    /// nowhere to write (issue #941), and during a recording ended it (issue #851).
    /// </summary>
    /// <remarks>
    /// A recording can end without this class: the device's own stop on re-initialization, a
    /// raw <c>StopStreamData</c>, a disconnect. Those end the stream session, so a
    /// <see cref="SdBusMode.Logging"/> record with no session behind it is released here
    /// rather than left to refuse SD operations forever. And a stop that was held back behind
    /// another operation can be dropped instead of sent: then the session comes back, and the bus
    /// is claimed for it again here.
    /// </remarks>
    internal bool IsHeldByLog()
    {
        // The mode is read before the session flag. Read the other way round, a flag read while a
        // start was still in LogStarting (session not begun yet) could be followed by that start
        // reaching Logging, and the release below would then free the bus under a live recording.
        if (Mode == SdBusMode.Logging && !host.IsLoggingToSdCard)
        {
            Move(SdBusMode.Logging, SdBusMode.LanActive);
        }
        else if (Mode is var released and (SdBusMode.LanActive or SdBusMode.SdBorrowed) && host.IsLoggingToSdCard)
        {
            Move(released, SdBusMode.Logging);
        }

        return Mode is SdBusMode.LogStarting or SdBusMode.Logging or SdBusMode.LogEnding;
    }

    /// <summary>
    /// The guard of a file operation again, for when it has the device to itself. A log start holds
    /// the device from its claim to its end, but can run while the operation waits for the device or
    /// between two of its exchanges, and the bus switch that comes next would end the recording.
    /// </summary>
    /// <exception cref="SdCardBusyException">A log or a format has the bus.</exception>
    internal void ThrowIfHeld()
    {
        if (IsHeld())
        {
            throw new SdCardBusyException(Array.Empty<string>());
        }
    }

    /// <summary>
    /// How many file operations (list, delete, download, storage query, CRC change) are between
    /// their guard and their end. A format refuses while any is, so an operation already past its
    /// guard (a list waiting out a "no card" recheck, say) cannot switch the bus away from a format
    /// that started during it, or resume a stream under it (#1138).
    /// </summary>
    private int _fileOperationsInFlight;

    /// <summary>Whether a file operation is between its guard and its end.</summary>
    internal bool HasFileOperations => Volatile.Read(ref _fileOperationsInFlight) > 0;

    /// <summary>
    /// The guard of a file operation: counts it in flight, then refuses if a log or a format holds
    /// the bus. Counted first and checked second, while a format claims first and checks the count
    /// second, both with full fences, so of a file operation and a format that race, at least one
    /// sees the other and refuses.
    /// </summary>
    /// <returns>The lease to dispose when the operation is over, its stream resume included.</returns>
    /// <exception cref="SdCardBusyException">A log or a format has the bus.</exception>
    internal FileOperationLease EnterFileOperation()
    {
        Interlocked.Increment(ref _fileOperationsInFlight);

        if (IsHeld())
        {
            Interlocked.Decrement(ref _fileOperationsInFlight);
            throw new SdCardBusyException(Array.Empty<string>());
        }

        return new FileOperationLease(this);
    }

    /// <summary>Ends what <see cref="EnterFileOperation"/> counted.</summary>
    internal readonly struct FileOperationLease : IDisposable
    {
        private readonly SdCardBus _owner;

        internal FileOperationLease(SdCardBus owner) => _owner = owner;

        public void Dispose() => Interlocked.Decrement(ref _owner._fileOperationsInFlight);
    }

    /// <summary>
    /// Gives the bus to the card: what <see cref="SdCardOperations.PrepareSdInterface"/> says. Calls
    /// <paramref name="beforeEachSend"/> ahead of each command. An operation passes its connection
    /// check, which throws once the connection it started on was replaced, so the rest of the switch
    /// never reaches the replacement board (#1135).
    /// </summary>
    internal void SwitchToCard(Action? beforeEachSend)
    {
        // The download's check comes before the generic one, so a link that dropped before the
        // switch reads as the download's lost connection, with its file name and byte count,
        // rather than as a bare DeviceNotConnectedException.
        beforeEachSend?.Invoke();
        host.EnsureConnected();

        if (host.IsUsbConnection)
        {
            beforeEachSend?.Invoke();
            host.Send(ScpiMessageProducer.DisableNetworkLan);
        }

        beforeEachSend?.Invoke();
        host.Send(ScpiMessageProducer.EnableStorageSd);

        Move(SdBusMode.LanActive, SdBusMode.SdBorrowed);
    }

    /// <summary>
    /// Gives the bus back to the LAN: what <see cref="SdCardOperations.PrepareWifiInterface"/> says.
    /// Calls <paramref name="beforeEachSend"/> ahead of each command, as <see cref="SwitchToCard"/> does.
    /// </summary>
    internal void SwitchToLan(Action? beforeEachSend)
    {
        beforeEachSend?.Invoke();
        host.EnsureConnected();

        beforeEachSend?.Invoke();
        host.Send(ScpiMessageProducer.DisableStorageSd);

        if (host.IsUsbConnection)
        {
            beforeEachSend?.Invoke();
            host.Send(ScpiMessageProducer.EnableNetworkLan);
        }

        Move(SdBusMode.SdBorrowed, SdBusMode.LanActive);
    }
}
