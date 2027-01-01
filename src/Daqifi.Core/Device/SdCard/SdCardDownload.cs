using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device.Internal;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// One download of a file from the SD card: switches the bus to the card, asks for the file, asks
/// again when the device was not ready, reads the device's reason when nothing came, and puts the
/// bus back. Made for each download by <see cref="SdCardOperations"/>, which pauses the stream
/// around it.
/// </summary>
/// <remarks>
/// <see cref="RunAsync"/> starts the transfer under the <see cref="SdCardDownloadWatchdog"/>. The
/// other methods run in the transfer, which can outlive the call when it was given up on. What the
/// two share is <see cref="_received"/>, <see cref="_failedBeforeTheEnd"/> and
/// <see cref="IsAbandoned"/>.
/// </remarks>
internal sealed class SdCardDownload
{
    /// <summary>
    /// SCPI error the device queues when <c>SD:GET</c> names a file or directory that is not on
    /// the card (firmware v3.9.0+, <c>SD_ASYNC_ERR_FILE_NOT_FOUND</c>).
    /// </summary>
    private const int ScpiFileNameNotFound = -256;

    /// <summary>
    /// SCPI error the device queues when it rejects the name <c>SD:GET</c> asked for (firmware
    /// v3.9.0+, <c>SD_ASYNC_ERR_FILE_NAME_ERROR</c>).
    /// </summary>
    private const int ScpiFileNameError = -257;

    /// <summary>
    /// SCPI error the device queues when <c>SD:GET</c> cannot open its file because the storage
    /// is unusable: no card mounted, access denied, out of file handles (firmware v3.9.0+,
    /// <c>SD_ASYNC_ERR_MASS_STORAGE</c>).
    /// </summary>
    private const int ScpiMassStorageError = -250;

    /// <summary>How many times a download asks the device to turn echo off before giving up.</summary>
    private const int EchoOffAttempts = 3;

    private readonly ISdCardOperationHost _host;
    private readonly SdCardOperations _card;
    private readonly SdCardBus _bus;
    private readonly SdCardDownloadWatchdog _watchdog;

    /// <summary>The connection the download started on, as <see cref="SdCardOperations.ConnectionGeneration"/> counts them.</summary>
    private readonly int _connection;

    /// <summary>
    /// The path every GET asks for, and the one its listed size and any exception name (issue #1174).
    /// </summary>
    private readonly string _fileName;

    private readonly Stream _destination;
    private readonly SdCardDownloadOptions? _options;
    private readonly SdCardReceivedBytes _received;

    /// <summary>
    /// The download's own clock (issue #637): it feeds the receiver's remaining budget and the
    /// duration reported on the result, and both are counted in the seconds-to-minutes range
    /// <see cref="ISdCardOperationHost.SdCardDownloadTimeout"/> allows.
    /// </summary>
    private readonly TimeProvider _clock;

    /// <summary>
    /// Whether an empty reply is not the whole answer. From firmware v3.9.0 a file the device could
    /// not open also ends with a bare EOF marker, and the device queues the reason on this transport
    /// (#959). Below it the queue never says why, so it is not read.
    /// </summary>
    private readonly bool _readsOpenFailure;

    /// <summary>Completed with a failure on this side of the link, while the device may still be sending.</summary>
    private readonly TaskCompletionSource<Exception> _failedBeforeTheEnd =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private TimeSpan _budget;
    private long _startedAt;

    /// <summary>
    /// Whether this download switched the bus to the SD card, and so has a switch to undo. One that
    /// stopped before it, such as when echo could not be confirmed off, leaves the interface as the
    /// caller had it.
    /// </summary>
    private bool _busSwitched;

    /// <summary>Whether the end of a transfer that was given up was asked for with SD commands.</summary>
    private bool _askedForCardState;

    /// <summary>
    /// Whether the error queue was read to its end before the last GET, so that what it holds after
    /// the GET came from the GET.
    /// </summary>
    private bool _queueWasEmpty;

    /// <summary>How often a "no card" in the error queue was answered by asking again.</summary>
    private int _queuedNoCardRechecks;

    internal SdCardDownload(
        ISdCardOperationHost host,
        SdCardOperations card,
        SdCardBus bus,
        SdCardDownloadWatchdog watchdog,
        int connection,
        string fileName,
        Stream destination,
        IProgress<SdCardTransferProgress>? progress,
        SdCardDownloadOptions? options)
    {
        _host = host;
        _card = card;
        _bus = bus;
        _watchdog = watchdog;
        _connection = connection;
        _fileName = fileName;
        _destination = destination;
        _options = options;
        _clock = host.TimeProvider;
        _received = new SdCardReceivedBytes(progress, _clock);
        _readsOpenFailure = host.Supports(DeviceFeature.SdGetOpenFailureError);
    }

    /// <summary>The size of the file, once <see cref="RunAsync"/> returned.</summary>
    internal long FileSize { get; private set; }

    /// <summary>The time since the transfer started.</summary>
    internal TimeSpan Duration => _clock.GetElapsedTime(_startedAt);

    /// <summary>Whether the transfer was given up on and left running (#399/#401), so the transport is still its own.</summary>
    internal bool IsAbandoned { get; private set; }

    /// <summary>Whether the connection the download started on is still the one that is up.</summary>
    internal bool IsStillConnected => _host.IsConnected && _card.ConnectionGeneration == _connection;

    /// <summary>
    /// Ends the download when its connection was replaced: nothing goes to the replacement board, and
    /// the caller gets the same lost-connection error as for a drop in the middle of the transfer.
    /// </summary>
    /// <remarks>
    /// Runs ahead of every command the download sends, the defensive stop through to the stream
    /// restore, including each one inside the bus switch and the helpers' retries, so the replacement
    /// board's SD, LAN and stream state are never touched.
    /// </remarks>
    internal void EnsureSameConnection()
    {
        if (_card.ConnectionGeneration != _connection)
        {
            throw SdCardTransferStalledException.ForLostConnection(_fileName, _received.Bytes);
        }
    }

    /// <summary>Downloads the file, and returns or throws even when the transfer hangs.</summary>
    internal Task RunAsync(CancellationToken cancellationToken)
    {
        _startedAt = _clock.GetTimestamp();
        _budget = _host.SdCardDownloadTimeout;

        return _watchdog.RunAsync(
            // One operation from echo-off to the end of the capture on both paths, so no other
            // caller's command (an echo-on among them) lands in between (#1083). Abandonable,
            // so a disconnect after the worker is given up on does not wait for it (#1097).
            (token, abandonedSignal) => _host.RunAbandonableExclusiveAsync(
                TransferAndRestoreBusAsync,
                abandonedSignal,
                token),
            _budget,
            _fileName,
            _received,
            () => IsStillConnected,
            cancellationToken,
            onWorkerAbandoned: () => IsAbandoned = true,
            _failedBeforeTheEnd.Task);
    }

    /// <summary>
    /// The transfer. It puts the bus back itself, inside the same exclusive block, because it is the
    /// one that knows when the link is free: a caller that gave up on it is long gone (#1215). So no
    /// other operation can start on the card in between either.
    /// </summary>
    private async Task TransferAndRestoreBusAsync(CancellationToken token)
    {
        _bus.ThrowIfHeld();

        try
        {
            // Echo first (#1083): with it on, every command below would be repeated into the raw
            // capture ahead of the file. Inside the operation lock, each command checks the
            // connection first: a reconnect since the download started must not get even the echo
            // query.
            await EnsureDeviceEchoOffAsync(token).ConfigureAwait(false);
            await (_readsOpenFailure
                ? ReceiveOrReadOpenFailureAsync(token)
                : ReceiveAsync(isFirst: true, token)).ConfigureAwait(false);
        }
        finally
        {
            if (_busSwitched)
            {
                RestoreBus();
            }

            if (_askedForCardState)
            {
                await ForgetRefusalsAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The v3.9.0+ download. All of it runs in one exclusive block, so no other caller's command
    /// lands between the GET and the reads of the error queue around it: a query could take the
    /// GET's error off the queue, and a failing command could add its own.
    /// </summary>
    private async Task ReceiveOrReadOpenFailureAsync(CancellationToken token)
    {
        // Empty the queue before the GET, so what it holds afterwards came from this
        // download and not from an earlier command (a stale -256 would turn a legitimately
        // empty file into "not found"). Read with SYSTem:ERRor? rather than cleared with
        // *CLS, which would also reset the status and event registers. Only a read that
        // reached "No error" is a boundary: one that stopped early may have left an older
        // entry behind, and then nothing read after the GET is blamed on it.
        await EmptyErrorQueueAsync(token).ConfigureAwait(false);

        var emptyRetries = 0;
        for (var isFirst = true; ; isFirst = false)
        {
            try
            {
                await ReceiveAsync(isFirst, token).ConfigureAwait(false);
            }
            // The same one retry as below v3.9.0 (#264), but in a capture of its own,
            // because the queue can only be read between captures. The read gives the
            // retry its own clean queue: the first attempt's error is not its answer.
            catch (SdCardEmptyTransferException) when (emptyRetries < SdCardOperations.SD_LIST_MAX_RETRIES)
            {
                emptyRetries++;
                await EmptyErrorQueueAsync(token).ConfigureAwait(false);
                continue;
            }
            // Read the device's reason for an empty reply before blaming the SD subsystem.
            catch (SdCardEmptyTransferException)
            {
                if (await IsNoCardToRecheckAsync(token).ConfigureAwait(false))
                {
                    continue;
                }

                throw;
            }
            // A reply that never started: strict-SCPI firmware answers a GET with no
            // card by sending nothing at all and queuing -241 (issue #1171). The queue
            // says so. Anything else leaves the stall standing.
            catch (SdCardTransferStalledException stall) when (
                stall is { Reason: SdCardTransferStallReason.NoDataReceived, BytesReceived: 0 })
            {
                if (await IsNoCardToRecheckAsync(token).ConfigureAwait(false))
                {
                    continue;
                }

                // The device gave no reason, so it may only be late.
                await _host.ExecuteRawCaptureAsync(
                    (stream, ct) => EndTransferAsync(NewReceiver(stream), stall, ct), token)
                    .ConfigureAwait(false);
                throw;
            }

            // A file the listing reported as 0 bytes downloads as a legitimate empty file
            // without throwing, but by now it may have been deleted, or the card may be
            // missing, and either answer is the same empty (or silent) reply. Read the
            // queue here too: it tells them apart, and it is the only read that takes the
            // device's queued error off the queue, where it would otherwise be left for
            // the next exchange to trip over (#898).
            if (FileSize == 0 && await IsNoCardToRecheckAsync(token).ConfigureAwait(false))
            {
                continue;
            }

            break;
        }
    }

    /// <summary>
    /// Reads the queue after a GET that drew no file bytes and throws the open failure it holds. A
    /// no-card answer there goes through the same recheck schedule as an in-band answer (#1077),
    /// wherever the empty reply came from: <c>true</c> means the wait is done and the queue read
    /// empty again, for the GET to go out once more in a capture of its own.
    /// </summary>
    private async Task<bool> IsNoCardToRecheckAsync(CancellationToken token)
    {
        try
        {
            await ThrowIfSdGetOpenFailedAsync(token).ConfigureAwait(false);
            return false;
        }
        catch (SdCardNotPresentException) when (_queuedNoCardRechecks < SdCardOperations.SD_NO_CARD_MAX_RECHECKS)
        {
            _queuedNoCardRechecks++;
            await Task.Delay(_host.SdNoCardRecheckDelay * _queuedNoCardRechecks, _clock, token).ConfigureAwait(false);
            await EmptyErrorQueueAsync(token).ConfigureAwait(false);
            return true;
        }
    }

    /// <summary>Switches the bus if this is the first GET, sends the GET, and reads its reply.</summary>
    private Task ReceiveAsync(bool isFirst, CancellationToken token) =>
        _host.ExecuteRawCaptureAsync(async (stream, ct) =>
        {
            // Prepare SD card interface. Transport-aware: over USB it hands the shared
            // SPI bus to the card, over WiFi/TCP it leaves the LAN up because the reply
            // comes back over that very connection (#598/#599). A v3.9.0+ retry finds
            // the bus already prepared by the first attempt.
            if (isFirst)
            {
                _busSwitched = true;
                _bus.SwitchToCard(EnsureSameConnection);
            }

            await SendGetAsync(_host.SdInterfaceSettleDelay, ct).ConfigureAwait(false);
            FileSize = await ReceiveReplyAsync(NewReceiver(stream), ct).ConfigureAwait(false);
        }, token);

    /// <summary>
    /// Asks for the file after <paramref name="delay"/>, and only on the connection the download
    /// started on. The first GET waits for the interface switch to settle, as the LIST, DELETE and
    /// space exchanges do.
    /// </summary>
    private async Task SendGetAsync(TimeSpan delay, CancellationToken token)
    {
        await Task.Delay(delay, _clock, token).ConfigureAwait(false);
        EnsureSameConnection();
        _host.Send(ScpiMessageProducer.GetSdFile(_fileName));
    }

    /// <summary>
    /// A receiver that is told what its transport's silence means.
    /// </summary>
    /// <remarks>
    /// Over USB serial a zero-length read is the per-read ReadTimeout firing on a device that is
    /// merely quiet; over TCP it is the peer's FIN and nothing else, and the socket keeps reporting
    /// itself readable either way. Over TCP the socket also never surfaces silence at all (ReadAsync
    /// ignores the receive timeout), so the inactivity window is the only thing standing between a
    /// device that stopped answering and the full 30-minute budget (#327). A reply that never starts
    /// gets that same window and no shorter one: a healthy GET can be slow to send its first byte,
    /// and the error queue cannot be asked why while the GET may still be answering, because the
    /// query's reply could land inside the file.
    /// </remarks>
    private SdCardFileReceiver NewReceiver(Stream stream) => new(
        stream,
        zeroLengthReadMeansClosed: !_host.IsUsbConnection,
        idleTimeout: _options?.IdleTimeout ?? _host.SdCardTransferIdleTimeout,
        asyncReadsIgnoreCancellation: _host.AsyncReadsIgnoreCancellation,
        timeProvider: _clock);

    /// <summary>
    /// Receives the file, and asks for it again when the device was not ready.
    /// </summary>
    /// <remarks>
    /// A marker-only (0-byte) transfer for a file the listing reports as non-empty means the device's
    /// SD subsystem wasn't ready when it opened the file, the same kind of transient condition the
    /// listing's retry already absorbs, so the GET goes out again a bounded number of times (see
    /// #264). Passing the listed size keeps that retry off a genuinely 0-byte file, which is a
    /// legitimate empty download rather than a wedged subsystem (#398 gap 2).
    /// </remarks>
    /// <returns>The size of the file.</returns>
    private async Task<long> ReceiveReplyAsync(
        SdCardFileReceiver receiver, CancellationToken token)
    {
        var listedFileSizeBytes = _card.TryGetListedFileSize(_fileName, _connection);
        var emptyRetries = 0;
        var noCardRechecks = 0;
        while (true)
        {
            try
            {
                // Each attempt gets what is left of the budget, never a fresh full
                // one: retries must not be able to push the wait for the file past
                // the deadline the caller was promised. Only its bytes start it again.
                return await receiver.ReceiveAsync(
                    _destination,
                    _fileName,
                    _received,
                    timeout: RemainingBudget(),
                    cancellationToken: token,
                    listedFileSizeBytes: listedFileSizeBytes,
                    timeoutAfterBytes: _budget).ConfigureAwait(false);
            }
            // A read the link's loss failed is the closed transport it is, with what
            // arrived before it, not a bare IOException (#1102). Only the receiver's
            // own read failure: a destination write that failed is the caller's to
            // see unchanged, and a read failure the receiver absorbed (closure after
            // the end-of-file marker) never reaches here.
            catch (Exception ex) when (receiver.IsTransportReadFailure(ex))
            {
                throw SdCardTransferStalledException.ForLostConnection(_fileName, _received.Bytes, ex);
            }
            // Only the marker-only case is retried. A SHORT transfer
            // (SdCardTruncatedTransferException, #539) is not, even though it is
            // the same kind of transient device condition: by then those bytes
            // have already been written to the caller's stream, which
            // this method cannot rewind, so a second attempt would append to the
            // garbage rather than replace it and could land on the listed size by
            // sheer accumulation. Letting it out is the honest answer — the caller
            // discards the stream and retries the download. A transfer that ended
            // on the device's own read-error marker (SdCardTransferErrorException,
            // #720) is left alone for the same reason. On v3.9.0+ the retry is
            // ReceiveOrReadOpenFailureAsync's, in a capture of its own.
            catch (SdCardEmptyTransferException)
                when (!_readsOpenFailure && emptyRetries < SdCardOperations.SD_LIST_MAX_RETRIES)
            {
                emptyRetries++;
                await SendGetAsync(_host.SdInterfaceSettleDelay, token).ConfigureAwait(false);
            }
            // The device answers presence from its last card-detect poll, and can
            // say "No SD Card Detected" for a card that is there. A listing asks
            // again on the same schedule before believing it (#896); so does a
            // download (#1077). The receiver kept the answer out of the caller's
            // stream, so the retry starts on an untouched destination.
            catch (SdCardNotPresentException) when (noCardRechecks < SdCardOperations.SD_NO_CARD_MAX_RECHECKS)
            {
                noCardRechecks++;
                await SendGetAsync(_host.SdNoCardRecheckDelay * noCardRechecks, token).ConfigureAwait(false);
            }
            // The transfer is over for us and not for the device. What it still sends
            // is read here, before the reader is back on the stream and before the bus
            // is put back, which the device refuses until it has sent it all (#1215).
            catch (Exception ex) when (LeavesRestOfFileOnLink(ex, receiver, _readsOpenFailure, _host.IsUsbConnection))
            {
                await EndTransferAsync(receiver, ex, token).ConfigureAwait(false);
                throw;
            }
        }
    }

    /// <summary>
    /// Reads and throws away what the device still sends of a file that is given up because of
    /// <paramref name="failure"/>, and closes the link when it cannot be confirmed that the file ended.
    /// </summary>
    private async Task EndTransferAsync(
        SdCardFileReceiver receiver, Exception failure, CancellationToken token)
    {
        _watchdog.OnDiscardingRestOfFile();
        if (!token.IsCancellationRequested)
        {
            _failedBeforeTheEnd.TrySetResult(failure);
        }

        // Only over USB: an SD command during a stalled reply can silence a board on WiFi.
        Action? stopSending = null;
        Action? switchCardOffAndAsk = null;
        if (_host.IsUsbConnection)
        {
            _askedForCardState = true;
            switchCardOffAndAsk = () =>
            {
                SendOnSameConnection(ScpiMessageProducer.DisableStorageSd);
                SendOnSameConnection(ScpiMessageProducer.GetStorageSdEnabled);
            };
            if (_host.Supports(DeviceFeature.SdTransferAbort))
            {
                stopSending = () => SendOnSameConnection(ScpiMessageProducer.AbortSdTransfer);
            }
        }

        var ended = await receiver
            .DiscardRestOfReplyAsync(stopSending, switchCardOffAndAsk, _budget, IsLinkToClose)
            .ConfigureAwait(false);
        if (ended || !IsLinkToClose())
        {
            return;
        }

        try
        {
            await _host.CloseUnusableLinkAsync(
                $"The device may still be sending '{_fileName}' after its download ended early, so the "
                + "connection was closed. Connect the device again.").ConfigureAwait(false);
        }
        catch
        {
            // A port that does not close cleanly is reported by the transport.
        }

        // A teardown closes the port under the reads here, and that is no link to close and to
        // report. The connection is read last, so that the state was that of this one.
        bool IsLinkToClose() => !_host.IsDisconnecting && IsStillConnected;

        void SendOnSameConnection(IOutboundMessage<string> command)
        {
            EnsureSameConnection();
            _host.Send(command);
        }
    }

    /// <summary>
    /// Puts the bus back, but not on a connection that replaced the one the download started on: that
    /// board never had its bus switched by this download. Each command checks again, so a replacement
    /// that arrives part-way through gets none of the rest.
    /// </summary>
    private void RestoreBus()
    {
        if (!IsStillConnected)
        {
            return;
        }

        try
        {
            _bus.SwitchToLan(EnsureSameConnection);
        }
        catch
        {
            // Best-effort; the device may have disconnected or been replaced. A completed
            // file is still returned, and a failure is not replaced by this one.
        }
    }

    /// <summary>
    /// Takes the errors off the queue that the device put there each time it refused to switch the
    /// card off. None of them is the answer to what the caller does next.
    /// </summary>
    private async Task ForgetRefusalsAsync()
    {
        try
        {
            await EmptyErrorQueueAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Best effort; the transfer's own failure stands.
        }
    }

    /// <summary>
    /// Whether the device may still be sending the file after a transfer ended with
    /// <paramref name="failure"/>. It may after each one but these: the device has answered that it
    /// sends no file, or the link is gone. A quiet link says nothing, because the device can pause,
    /// and neither does marker text that came too early, because a file can hold it.
    /// </summary>
    /// <param name="failure">How the transfer ended.</param>
    /// <param name="receiver">The receiver it ended in.</param>
    /// <param name="silenceIsExplained">
    /// Whether the caller first asks the device why a reply never began.
    /// </param>
    /// <param name="canAsk">
    /// Whether the device can be asked if it is done. Where it cannot, the receiver's own finding that
    /// the device reported a read error stands.
    /// </param>
    private static bool LeavesRestOfFileOnLink(
        Exception failure, SdCardFileReceiver receiver, bool silenceIsExplained, bool canAsk) => failure switch
    {
        SdCardTransferStalledException { Reason: SdCardTransferStallReason.TransportClosed } => false,
        SdCardTransferStalledException { Reason: SdCardTransferStallReason.NoDataReceived, BytesReceived: 0 }
            => !silenceIsExplained,
        SdCardNotPresentException or SdCardEmptyTransferException => false,
        SdCardTransferErrorException => canAsk,
        _ => !receiver.IsTransportReadFailure(failure),
    };

    /// <summary>
    /// Reads the device's SCPI error queue after an <c>SD:GET</c> that came back empty, and throws
    /// if the device queued an open failure for it there (firmware v3.9.0+, #959). Returns when
    /// it did not, which leaves the caller's own answer (an empty transfer, or a legitimately
    /// empty file) standing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The device cannot push the error while it streams the reply, so it records it and queues
    /// it at the next command it receives on the same transport, before running that command.
    /// It records it before it sends the EOF marker, so once Core has seen the marker, the first
    /// <c>SYSTem:ERRor?</c> is enough to queue it and read it back. It is read to empty rather
    /// than once, so nothing is left behind to make the next connect fail (#898).
    /// </para>
    /// <para>
    /// What it reads is blamed on the GET only when <see cref="_queueWasEmpty"/>: the read
    /// before that GET, in the same exclusive block, reached "No error", so nothing older is on
    /// the queue. Otherwise an older entry may be among them, so the queue is still read, to take
    /// the GET's own error off it, but not classified, and the download's own answer stands.
    /// </para>
    /// <para>
    /// Best effort (see <see cref="SdCardOperations.ReadErrorQueueAsync"/>): if the read itself fails, the
    /// download's own answer is still the right one.
    /// </para>
    /// </remarks>
    /// <exception cref="SdCardFileNotFoundException">The device reported -256 or -257.</exception>
    /// <exception cref="SdCardFilesystemException">The device reported -250.</exception>
    /// <exception cref="SdCardNotPresentException">The device reported -241, no card (issue #1171).</exception>
    private async Task ThrowIfSdGetOpenFailedAsync(CancellationToken cancellationToken)
    {
        var drain = await _card.ReadErrorQueueAsync(cancellationToken, EnsureSameConnection).ConfigureAwait(false);
        if (!_queueWasEmpty || drain is not { } read)
        {
            return;
        }

        var failure = ClassifySdGetOpenFailure(_fileName, read.Entries);
        if (failure != null)
        {
            throw failure;
        }
    }

    /// <summary>
    /// Turns the device's echo off and confirms it from the device's own answer, before a
    /// download sends anything it reads a file back from (#1083).
    /// </summary>
    /// <remarks>
    /// With echo on, the bus-switch and GET commands are repeated into the raw capture and read as
    /// the start of the file, and the download reports success. So the answer to the echo query
    /// has to say off (<c>-1</c>; the firmware echoes for both <c>0</c> and <c>1</c>). A missing
    /// or contrary answer, or a failed exchange, is asked again; after
    /// <see cref="EchoOffAttempts"/> the download fails before anything reaches the destination.
    /// </remarks>
    /// <exception cref="DeviceCommandFailedException">Echo was not confirmed off.</exception>
    private async Task EnsureDeviceEchoOffAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<string> lastAnswer = Array.Empty<string>();
        for (var attempt = 0; attempt < EchoOffAttempts; attempt++)
        {
            // The download's connection check, ahead of every attempt, so an attempt after the
            // connection was replaced never reaches the replacement board.
            EnsureSameConnection();
            try
            {
                // The check goes inside the exchange too, ahead of each of its two sends.
                lastAnswer = await _host.TurnDeviceEchoOffAsync(cancellationToken, EnsureSameConnection).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException
                and not DeviceNotConnectedException
                and not TransportNotConnectedException
                and not SdCardTransferStalledException)
            {
                // A closed link is the caller's to see as it is; anything else this connection can
                // still recover from is asked again.
                lastAnswer = Array.Empty<string>();
                continue;
            }

            if (EchoIsOff(lastAnswer))
            {
                return;
            }
        }

        var command = ScpiMessageProducer.DisableDeviceEcho.Data;
        var response = lastAnswer.Count == 0 ? null : string.Join("\n", lastAnswer);
        throw EchoSetting(lastAnswer) is "0" or "1"
            ? DeviceCommandFailedException.Contradicted(command, "still reported its command echo on", response!)
            : DeviceCommandFailedException.Unconfirmed(command, response);
    }

    /// <summary>
    /// Whether the last echo setting in an answer to <c>SYSTem:ECHO?</c> is off. The answer is a
    /// bare <c>-1</c>, <c>0</c> or <c>1</c>, possibly behind the prompt; the echo of the command
    /// that preceded it is a whole command line and never matches.
    /// </summary>
    internal static bool EchoIsOff(IReadOnlyList<string> answer) => EchoSetting(answer) == "-1";

    /// <summary>The last echo setting in an answer to <c>SYSTem:ECHO?</c>, or <c>null</c> for none.</summary>
    private static string? EchoSetting(IReadOnlyList<string> answer)
    {
        string? setting = null;
        foreach (var raw in answer)
        {
            var line = raw.Trim();
            if (line.StartsWith("DAQIFI>", StringComparison.OrdinalIgnoreCase))
            {
                line = line["DAQIFI>".Length..].Trim();
            }

            if (line is "-1" or "0" or "1")
            {
                setting = line;
            }
        }

        return setting;
    }

    /// <summary>
    /// Reads the error queue to its end, and notes in <see cref="_queueWasEmpty"/> whether it
    /// reached "No error". It did not when the read failed or stopped early.
    /// </summary>
    private async Task EmptyErrorQueueAsync(CancellationToken cancellationToken)
    {
        var drain = await _card.ReadErrorQueueAsync(cancellationToken, EnsureSameConnection).ConfigureAwait(false);
        _queueWasEmpty = drain?.ReachedEmpty == true;
    }

    /// <summary>
    /// Picks the open failure out of the error-queue entries read after an empty <c>SD:GET</c>,
    /// or returns <c>null</c> when none of them is one.
    /// </summary>
    /// <remarks>
    /// The queue is read empty before the GET, so this normally sees at most one entry. If more
    /// than one arrives anyway, the newest matching entry wins, because the device queues its
    /// open failure at the latest command boundary. Entries with other codes are not about this
    /// file and do not change the answer. They are still carried in the exception's
    /// <see cref="DaqifiDeviceException.RawDeviceResponse"/>.
    /// <para>
    /// <see cref="SdCardOperations.ScpiErrorCodeHardwareMissing"/> is no card: strict-SCPI firmware queues it in
    /// place of today's "No SD Card Detected" text (issue #1171).
    /// </para>
    /// </remarks>
    internal static SdCardOperationException? ClassifySdGetOpenFailure(
        string fileName, IReadOnlyList<string> queuedErrors)
    {
        for (var i = queuedErrors.Count - 1; i >= 0; i--)
        {
            var entry = queuedErrors[i];
            if (!ScpiResponseClassifier.TryParseSystemErrorReplyCode(entry, out var code))
            {
                continue;
            }

            switch (code)
            {
                case ScpiFileNameNotFound:
                case ScpiFileNameError:
                    return new SdCardFileNotFoundException(fileName, code, queuedErrors, entry);
                case ScpiMassStorageError:
                    return new SdCardFilesystemException(queuedErrors, entry, entry);
                case SdCardOperations.ScpiErrorCodeHardwareMissing:
                    return new SdCardNotPresentException(queuedErrors, entry);
            }
        }

        return null;
    }

    /// <summary>
    /// The part of the budget not yet consumed, floored at zero (a negative
    /// timeout is not a legal <see cref="CancellationTokenSource"/> delay).
    /// </summary>
    private TimeSpan RemainingBudget()
    {
        var remaining = _budget - Duration;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }
}
