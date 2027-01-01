using Daqifi.Core.Communication;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.Internal;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Formats the SD card, and remembers a format that its caller gave up on while the device may
/// still run it: the card stays claimed until <see cref="ResolveUnfinishedAsync"/> sees it over.
/// </summary>
internal sealed class SdCardFormatter(
    ISdCardOperationHost host, SdCardOperations card, SdCardBus bus, SdCardDownloadWatchdog downloads)
{
    /// <summary>
    /// How long <see cref="FormatAsync"/> waits between two <c>SYSTem:STORage:SD:FORmat?</c>
    /// queries while the device formats the card.
    /// </summary>
    private static readonly TimeSpan SdFormatPollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// How long <see cref="FormatAsync"/> waits for the device to report the format finished
    /// before it hands the bus back anyway.
    /// </summary>
    /// <remarks>
    /// The device writes the file system's tables, not the whole card, which takes seconds even
    /// on a large card; the firmware's own format wait was 30 s. A device that is still formatting
    /// after this is not going to finish usefully, and one that no longer answers is gone.
    /// </remarks>
    private static readonly TimeSpan SdFormatCompletionTimeout = TimeSpan.FromMinutes(2);

    /// <summary><c>SYSTem:STORage:SD:FORmat?</c> status: no format running, none to report.</summary>
    private const int SdFormatStatusIdle = 0;

    /// <summary><c>SYSTem:STORage:SD:FORmat?</c> status: the format is running.</summary>
    private const int SdFormatStatusRunning = 1;

    /// <summary><c>SYSTem:STORage:SD:FORmat?</c> status: the format failed.</summary>
    private const int SdFormatStatusFailed = -1;

    private readonly ISdCardOperationHost _host = host;
    private readonly SdCardOperations _card = card;
    private readonly SdCardBus _bus = bus;
    private readonly SdCardDownloadWatchdog _downloads = downloads;

    /// <summary>
    /// Formats the entire SD card, erasing all data, and returns once the device has finished
    /// and the shared bus is back with the LAN.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    /// <remarks>
    /// <para>
    /// The device starts the format and answers at once, then formats in the background, and it
    /// refuses <c>SD:ENAble 0</c> (<c>-200</c>) for as long as the format runs. So the bus is
    /// handed back only once <c>SYSTem:STORage:SD:FORmat?</c> stops reporting the format as
    /// running: before this the call returned straight after the format command and SD storage
    /// stayed on, with the LAN not restored (issue #941). The bus goes over to the card through
    /// <see cref="SdCardBus.SwitchToCard"/>, as for a list or a delete, and back through
    /// <see cref="SdCardBus.SwitchToLan"/>.
    /// </para>
    /// <para>
    /// The format holds the bus (<see cref="SdBusMode.Formatting"/>) from its claim to the
    /// hand-back, so other SD operations refuse in between. The wait is bounded by
    /// <see cref="SdFormatCompletionTimeout"/>. A device that does not know the query
    /// (<c>-113</c>) gets the hand-back at once, best effort. A cancellation or a timeout after the
    /// format command has gone out stops the wait but not the format: the card stays claimed
    /// (<see cref="SdBusMode.FormatUnfinished"/>) and a silenced stream stays stopped until a later
    /// SD operation sees the format over (<see cref="ResolveUnfinishedAsync"/>), hands the
    /// bus back and resumes the stream.
    /// </para>
    /// <para>
    /// A refusal is read from the error queue (issue #991): the queue is read to "No error" and the
    /// format is followed by <c>SYSTem:ERRor?</c>, in one exclusive block, so <c>-241</c> reports no
    /// card and any other code a refusal, on firmware that no longer prints either in-band. Today's
    /// "No SD Card Detected" text and <c>**ERROR</c> line still count when no queue reply arrived.
    /// </para>
    /// </remarks>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected, or the connection the format started on was replaced; no command goes to the replacement.</exception>
    /// <exception cref="SdCardBusyException">Thrown when the device is logging to SD card, or another format holds the card.</exception>
    /// <exception cref="SdCardNotPresentException">Thrown when the device refused the format because no card is fitted.</exception>
    /// <exception cref="SdCardOperationException">Thrown when the device refused the format, or reported that it failed.</exception>
    /// <exception cref="TimeoutException">Thrown when the device still reports the format running at the time limit.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    internal async Task FormatAsync(CancellationToken cancellationToken = default)
    {
        // Read before the connection check, so a connection that ends anywhere after it shows as
        // a newer generation and a stream paused below is never resumed on its successor.
        var connection = _card.ConnectionGeneration;

        _host.EnsureConnected();

        // The board this format is for, kept with an unfinished format so a later connection to
        // a different board is never handed its cleanup (#1138). Only a serial
        // reported on this connection counts; a cached one may name the previous board.
        var board = _card.BoardIdentifiedOn(connection);

        await ResolveUnfinishedAsync(cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();

        // Before the claim, so a refused format has nothing to hand back.
        var streamsHere = await _card.StreamsToThisConnectionAsync(connection: null, cancellationToken).ConfigureAwait(false);

        // Claimed for the whole format, the gaps between status polls included: the text-exchange
        // lock is free during a poll delay, and a list or delete that got in there would switch
        // SD storage off and the LAN on under the running format.
        var claimedFrom = _bus.Claim(SdBusMode.Formatting);

        // And the other order: a file operation already past its guard (a list between its
        // "no card" rechecks, a download, an abandoned transfer still holding its gate) would go
        // on switching the bus and resume its stream under the format, so the format refuses.
        // The claim above comes first, so an operation arriving from here on is refused instead.
        if (_bus.HasFileOperations || !_downloads.IsIdle)
        {
            _bus.Move(SdBusMode.Formatting, claimedFrom);
            throw new SdCardBusyException(Array.Empty<string>());
        }

        var wasStreaming = false;
        var formatSent = false;
        var formatOver = false;

        try
        {
            // Every command this format sends is for the connection it started on, so each send
            // point checks that connection is still the one up, right before it sends (#1138): a reconnect anywhere in between must not hand the replacement
            // board a stream stop, a bus switch or, worst, the FORmat that erases its card.
            ThrowIfConnectionReplaced(connection, formatSent: false);
            wasStreaming = streamsHere && _card.PauseStreamingForSdOperation();

            // The bus switch and its settle wait are the exchange's prepare phase, as for a
            // listing: the card is not ready for a command straight after the switch. The first
            // status query goes in the same exchange, so a refusal of the format comes back with
            // the "not running" status that proves it.
            //
            // SYSTem:ERRor? right after the format carries the device's verdict on it: strict-SCPI
            // firmware (daqifi-nyquist-firmware#1274) prints neither "No SD Card Detected" nor the
            // **ERROR line, and queues the refusal instead (issue #991). The queue is read to
            // "No error" first, in the same exclusive block, so the entry that query pops is the
            // format's own, as for a list, a storage query or a delete.
            IReadOnlyList<string> reply = Array.Empty<string>();
            var queueWasEmpty = false;
            await _host.RunExclusiveAsync(
                async ct =>
                {
                    queueWasEmpty = await _card.ReadErrorQueueAsync(
                            ct, () => ThrowIfConnectionReplaced(connection, formatSent: false))
                        .ConfigureAwait(false) is { ReachedEmpty: true };

                    reply = await _host.ExecuteTextCommandAsync(
                        () =>
                        {
                            // Under the exchange's lock, after the settle wait, with nothing
                            // between this check and the send: a teardown waits for the exchange
                            // to finish before it ends the connection.
                            ThrowIfConnectionReplaced(connection, formatSent: false);
                            _host.Send(ScpiMessageProducer.FormatSdCard);
                            formatSent = true;
                            _host.Send(ScpiMessageProducer.GetSystemError);
                            _host.Send(ScpiMessageProducer.GetSdFormatStatus);
                        },
                        cancellationToken: ct,
                        prepareAsync: token => _card.PrepareSdInterfaceAndSettleAsync(
                            () => ThrowIfConnectionReplaced(connection, formatSent: false),
                            token)).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);

            var (outcome, lastReply, refusal) = await WaitForFormatToFinishAsync(reply, queueWasEmpty, connection, cancellationToken).ConfigureAwait(false);

            formatOver = outcome != SdFormatOutcome.StillRunning;

            switch (outcome)
            {
                case SdFormatOutcome.NoCard:
                    throw new SdCardNotPresentException(lastReply, refusal);
                case SdFormatOutcome.Refused:
                    throw new SdCardOperationException("The device refused the SD card format: " + refusal, lastReply, refusal);
                case SdFormatOutcome.Failed:
                    throw new SdCardOperationException("The device reported that the SD card format failed.", lastReply);
                case SdFormatOutcome.StillRunning:
                    throw new TimeoutException(
                        $"The device was still formatting the SD card after {SdFormatCompletionTimeout.TotalSeconds:0} s. " +
                        "The card stays claimed until the device reports the format over; the next SD operation checks.");
            }
        }
        finally
        {
            var replaced = !_card.IsCurrentConnection(connection);
            if (replaced && !formatSent)
            {
                // The connection this format started on is gone and nothing was formatted. The
                // hand-back commands belong to that connection, not to its replacement: only the
                // record is released.
                _bus.Move(SdBusMode.Formatting, SdBusMode.LanActive);
            }
            else if (!replaced && (!formatSent || formatOver || !_host.IsConnected))
            {
                // Nothing is formatting (or the link is gone): hand the bus back, then, in a
                // finally so it also follows a failure, resume a stream the stop above silenced.
                ReleaseBusAfterFormat(wasStreaming, connection);
            }
            else
            {
                // Cancelled, timed out, a poll failed, or the connection was replaced while the
                // device may still be formatting. A replacement gets no cleanup commands, and the
                // stream stays with the connection it was paused on (it carries that generation).
                // It refuses SD:ENAble 0 until it is done, and a stream restarted now would run
                // while the card formats, so the card stays claimed and the stream stays stopped
                // until a later SD operation sees the format over (ResolveUnfinishedAsync).
                Volatile.Write(ref _unfinishedFormatPausedStreamOn, wasStreaming ? connection : 0);
                Volatile.Write(ref _unfinishedFormatOn, connection);
                Volatile.Write(ref _unfinishedFormatBoard, board);
                _bus.Move(SdBusMode.Formatting, SdBusMode.FormatUnfinished);
            }
        }
    }

    /// <summary>What a <see cref="FormatAsync"/> wait ended on.</summary>
    private enum SdFormatOutcome
    {
        /// <summary>The device reports the format over: done, or idle after running.</summary>
        Finished,

        /// <summary>The device does not know the status query (<c>-113</c>); there is nothing to wait on.</summary>
        StatusUnknown,

        /// <summary>The device reported the format failed.</summary>
        Failed,

        /// <summary>
        /// The device refused the format: an in-band error, then idle with no run in between; or a
        /// refusal the error queue confirmed, reported once any earlier format it reports is over.
        /// </summary>
        Refused,

        /// <summary>The device refused the format because no card is fitted.</summary>
        NoCard,

        /// <summary>The time limit ran out with the format not reported over.</summary>
        StillRunning,
    }

    /// <summary>
    /// The connection (<see cref="SdCardOperations.ConnectionGeneration"/>) on which the format a cancelled or
    /// timed-out <see cref="FormatAsync"/> left <see cref="SdBusMode.FormatUnfinished"/>
    /// silenced a live stream, or 0 when it silenced none. The stream comes back once the format
    /// is seen over, and only if that connection is still the one up.
    /// </summary>
    private int _unfinishedFormatPausedStreamOn;

    /// <summary>
    /// The connection (<see cref="SdCardOperations.ConnectionGeneration"/>) an unfinished format
    /// (<see cref="SdBusMode.FormatUnfinished"/>) was sent on.
    /// </summary>
    private int _unfinishedFormatOn;

    /// <summary>
    /// The serial number of the board an unfinished format (<see cref="SdBusMode.FormatUnfinished"/>)
    /// was sent to, empty when the board had not reported one.
    /// </summary>
    private string? _unfinishedFormatBoard;

    /// <summary>
    /// When a format call ended with the device possibly still formatting
    /// (<see cref="SdBusMode.FormatUnfinished"/>), asks <c>SYSTem:STORage:SD:FORmat?</c> once. If
    /// the format is over, hands the bus back and resumes the stream that format had silenced;
    /// otherwise the card stays claimed, and the caller's <see cref="SdCardBus.IsHeld"/> guard refuses.
    /// </summary>
    /// <remarks>
    /// On a later connection the check only goes ahead when that connection is to the same board,
    /// identified by the serial number a status reported on that connection, or else by asking for
    /// it, which changes nothing on the board. A different board never owned the format: the claim
    /// is released locally and that board is sent nothing more, so a status query, an SD disable or
    /// a LAN enable never interrupts what it is doing (#1138). While the board does
    /// not say which one it is, the card stays claimed (issue #1155).
    /// </remarks>
    internal async Task ResolveUnfinishedAsync(CancellationToken cancellationToken)
    {
        // Taken back to Formatting while asking, so a second caller arriving meanwhile is refused
        // rather than asking too.
        if (!_bus.Move(SdBusMode.FormatUnfinished, SdBusMode.Formatting))
        {
            return;
        }

        // The connection this check asks on. A reply that arrives after it was replaced is not
        // taken as an answer, and the hand-back only goes to this connection (#1138): the card stays claimed, and the next SD operation asks the board then up.
        var queriedOn = _card.ConnectionGeneration;

        if (queriedOn != Volatile.Read(ref _unfinishedFormatOn))
        {
            bool? isTheFormattingBoard = null;
            try
            {
                isTheFormattingBoard =
                    await IsFormattingBoardUpAsync(queriedOn, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (isTheFormattingBoard == null)
                {
                    // Not known which board this is. The card can still be formatting, so it stays
                    // claimed, and the next SD operation asks again (issue #1155).
                    _bus.Move(SdBusMode.Formatting, SdBusMode.FormatUnfinished);
                }
            }

            if (isTheFormattingBoard == false)
            {
                // A reconnect to a board that did not own the format: release the claim, send nothing.
                Interlocked.Exchange(ref _unfinishedFormatPausedStreamOn, 0);
                _bus.Move(SdBusMode.Formatting, SdBusMode.LanActive);
            }

            if (isTheFormattingBoard != true)
            {
                return;
            }
        }

        var formatOver = false;
        try
        {
            var reply = await _host.ExecuteTextCommandAsync(
                () => _host.Send(ScpiMessageProducer.GetSdFormatStatus),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            formatOver = _card.IsCurrentConnection(queriedOn)
                && (TryReadFormatStatus(reply, out var status)
                    ? status != SdFormatStatusRunning
                    : IsUndefinedHeaderReply(reply));
        }
        finally
        {
            if (formatOver || !_host.IsConnected)
            {
                var pausedOn = Interlocked.Exchange(ref _unfinishedFormatPausedStreamOn, 0);
                var resume = pausedOn != 0
                    && pausedOn == queriedOn
                    && !_host.IsStreaming;
                ReleaseBusAfterFormat(resume, queriedOn);
            }
            else
            {
                _bus.Move(SdBusMode.Formatting, SdBusMode.FormatUnfinished);
            }
        }
    }

    /// <summary>
    /// Whether the board on <paramref name="connection"/> is the one an unfinished format was sent to. A
    /// board that has reported no serial number on this connection is asked for it, whatever the
    /// cached metadata still says.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> for another board, and when one of the two has no serial number to compare:
    /// the claim could then never end. <see langword="null"/> when the board did not answer, or was
    /// replaced meanwhile.
    /// </returns>
    private async Task<bool?> IsFormattingBoardUpAsync(int connection, CancellationToken cancellationToken)
    {
        var formattingBoard = Volatile.Read(ref _unfinishedFormatBoard);
        if (string.IsNullOrEmpty(formattingBoard))
        {
            return false;
        }

        var boardUp = _card.BoardIdentifiedOn(connection)
            ?? await _host.AskBoardSerialNumberAsync(cancellationToken).ConfigureAwait(false);

        return boardUp == null || !_card.IsCurrentConnection(connection)
            ? null
            : string.Equals(formattingBoard, boardUp, StringComparison.Ordinal);
    }

    /// <summary>True when the reply's last error is <c>-113</c>: the device does not know the query.</summary>
    private static bool IsUndefinedHeaderReply(IReadOnlyList<string> reply) =>
        ScpiResponseClassifier.GetLastScpiErrorLine(reply) is { } error
        && ScpiResponseClassifier.TryExtractErrorCode(error, out var code)
        && code == SdCardOperations.ScpiErrorCodeUndefinedHeader;

    /// <summary>
    /// Asks <c>SYSTem:STORage:SD:FORmat?</c> until the device no longer reports the format as
    /// running, the device turns out not to know the query, or
    /// <see cref="SdFormatCompletionTimeout"/> runs out.
    /// </summary>
    /// <returns>
    /// What the wait ended on, the reply that ended it, and the device's refusal of the format
    /// when it refused.
    /// </returns>
    /// <remarks>
    /// A reply with no status in it is not taken as an answer: the device can be slow to answer
    /// while it formats, so only the time limit ends the wait on silence. Idle after running is
    /// a format that finished and whose result something else already read off the device. An
    /// error before any "running" is held on to: the status that shows the format never started
    /// can arrive in a later reply than the refusal.
    /// </remarks>
    /// <exception cref="DeviceNotConnectedException">
    /// The connection the format started on (<paramref name="connection"/>) was replaced: a status
    /// from the replacement says nothing about this format (#1138).
    /// </exception>
    private async Task<(SdFormatOutcome Outcome, IReadOnlyList<string> Reply, string? Refusal)> WaitForFormatToFinishAsync(
        IReadOnlyList<string> firstReply, bool queueWasEmpty, int connection, CancellationToken cancellationToken)
    {
        var start = _host.TimeProvider.GetTimestamp();
        var reply = firstReply;
        string? refusal = null;
        string? confirmedRefusal = null;
        var sawRunning = false;

        while (true)
        {
            // Before reading each reply: one that arrived after a reconnect may be the
            // replacement board's, and its "idle" is not this format's result.
            ThrowIfConnectionReplaced(connection);

            if (!sawRunning)
            {
                // The format's verdict, from the SYSTem:ERRor? that followed it (issue #991):
                // -241 is no card, any other code a refusal, and -113 is the status query's, not
                // the format's. Strict-SCPI firmware puts it nowhere else. Read the way the list,
                // storage and delete read theirs, so today's in-band texts still count as a
                // fallback when no queue reply arrived, and a queue reply that cannot be pinned on
                // the format (the drain stopped early) is not used.
                var verdict = ErrorQueueVerdict.ReadAfterDrain(reply, queueWasEmpty);
                var refused = verdict.IsRefusal && verdict.ErrorCode != SdCardOperations.ScpiErrorCodeUndefinedHeader;

                // The volunteered line is preferred for the message while the firmware prints one,
                // as for the storage query; the queue's reply stands in for it once it does not.
                var error = refused
                    ? ScpiResponseClassifier.GetLastScpiErrorLine(reply) ?? verdict.ErrorLine
                    : null;

                if (SdCardOperations.ContainsNoSdCardMarker(reply) || verdict.ErrorCode == SdCardOperations.ScpiErrorCodeHardwareMissing)
                {
                    return (SdFormatOutcome.NoCard, reply, error ?? refusal);
                }

                refusal = error ?? refusal;

                // A refusal the queue confirmed, the drain having read it empty first, is this
                // call's own whatever the status says next: the device refuses a second format
                // while one runs, and FORmat? then reports the earlier one (#1138).
                // So the wait goes on while that format runs, keeping the bus, and the refusal is
                // reported once it is over, never that format's result.
                if (refused && ScpiResponseClassifier.IsSystemErrorReplyLine(verdict.ErrorLine!))
                {
                    confirmedRefusal ??= error;
                }
            }

            if (TryReadFormatStatus(reply, out var status))
            {
                if (status == SdFormatStatusRunning)
                {
                    sawRunning = true;
                }
                else if (confirmedRefusal != null)
                {
                    return (SdFormatOutcome.Refused, reply, confirmedRefusal);
                }
                else if (status == SdFormatStatusFailed)
                {
                    return (SdFormatOutcome.Failed, reply, null);
                }
                else if (status == SdFormatStatusIdle && !sawRunning && refusal != null)
                {
                    return (SdFormatOutcome.Refused, reply, refusal);
                }
                else
                {
                    return (SdFormatOutcome.Finished, reply, null);
                }
            }
            else if (IsUndefinedHeaderReply(reply))
            {
                return confirmedRefusal != null
                    ? (SdFormatOutcome.Refused, reply, confirmedRefusal)
                    : (SdFormatOutcome.StatusUnknown, reply, null);
            }

            if (_host.TimeProvider.GetElapsedTime(start) >= SdFormatCompletionTimeout)
            {
                return (SdFormatOutcome.StillRunning, reply, null);
            }

            await Task.Delay(SdFormatPollInterval, _host.TimeProvider, cancellationToken).ConfigureAwait(false);

            // And before each poll, so no status query goes to a replacement connection.
            ThrowIfConnectionReplaced(connection);

            reply = await _host.ExecuteTextCommandAsync(
                () => _host.Send(ScpiMessageProducer.GetSdFormatStatus),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ends a format whose connection was replaced: before the format command went out nothing
    /// was formatted and nothing goes to the replacement; after it, the outcome on the original
    /// board is unknown.
    /// </summary>
    /// <param name="connection">The connection generation the format captured at its start.</param>
    /// <param name="formatSent">Whether the format command has gone out on that connection.</param>
    private void ThrowIfConnectionReplaced(int connection, bool formatSent = true)
    {
        if (!_card.IsCurrentConnection(connection))
        {
            throw new DeviceNotConnectedException(formatSent
                ? "The connection the SD card format started on ended before the device reported the format over; its outcome is unknown."
                : "The connection the SD card format started on ended before the format command was sent; nothing was formatted.");
        }
    }

    /// <summary>
    /// Reads the status from a <c>SYSTem:STORage:SD:FORmat?</c> reply (<c>status,progress</c>):
    /// the last line made of two integers.
    /// </summary>
    private static bool TryReadFormatStatus(IReadOnlyList<string> lines, out int status)
    {
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var fields = lines[i].Trim().Split(',');
            if (fields.Length == 2
                && int.TryParse(fields[0].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out status)
                && int.TryParse(fields[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                return true;
            }
        }

        status = 0;
        return false;
    }

    /// <summary>
    /// Ends a format's claim on the bus: switches SD storage off and, over USB, the LAN back on,
    /// releases the <see cref="SdBusMode.Formatting"/> record, and only then resumes a stream the
    /// format silenced. Best effort: it runs from a <c>finally</c>, where a send that fails on a
    /// dropped link must not replace the format's own outcome.
    /// </summary>
    /// <param name="resumeStream">Whether to resume a stream the format silenced.</param>
    /// <param name="connection">
    /// The connection generation the hand-back belongs to. Each send checks it is still the one
    /// up, right before sending: a reconnect part-way through the hand-back leaves the rest of
    /// it, the stream restart included, off the replacement board, and only the record is
    /// released (#1138).
    /// </param>
    private void ReleaseBusAfterFormat(bool resumeStream, int connection)
    {
        try
        {
            if (_host.IsConnected && _card.IsCurrentConnection(connection))
            {
                _host.Send(ScpiMessageProducer.DisableStorageSd);

                if (_host.IsUsbConnection && _card.IsCurrentConnection(connection))
                {
                    _host.Send(ScpiMessageProducer.EnableNetworkLan);
                }
            }
        }
        catch
        {
            // The link went between the check and the send: nothing left to hand back to.
        }

        _bus.Move(SdBusMode.Formatting, SdBusMode.LanActive);

        if (_card.IsCurrentConnection(connection))
        {
            _card.RestoreStreamingIfNeeded(resumeStream);
        }
    }
}
