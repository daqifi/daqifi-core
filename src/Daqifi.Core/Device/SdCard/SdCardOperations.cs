using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Communication;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.Internal;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// The <see cref="ISdCardOperations"/> implementation, extracted from
/// <see cref="DaqifiStreamingDevice"/> so the device delegates rather than hosts it. That includes
/// the shared-SPI-bus handover (<see cref="PrepareSdInterface"/> /
/// <see cref="PrepareWifiInterface"/>), which every operation here depends on.
/// </summary>
/// <remarks>
/// Holds the SD-scoped device state — whether a logging session is running, the most recent
/// directory listing, and the single-download gate — so that state lives next to the only code
/// that reads it. Everything that touches the wire goes through
/// <see cref="ISdCardOperationHost"/>, which keeps the device's virtual members (and therefore
/// any subclass override of them) in the path.
/// </remarks>
internal sealed class SdCardOperations
{
    /// <summary>
    /// Spacing between the SCPI commands that start an SD logging session. Was an unnamed
    /// <c>100</c> repeated six times; named because these are now driven by
    /// <see cref="ISdCardOperationHost.TimeProvider"/> (issue #637). The duration is unchanged,
    /// and it is deliberately its own constant rather than a reuse of
    /// <see cref="ISdCardOperationHost.SdInterfaceSettleDelay"/>: that one is the SPI-bus
    /// interface switch settling, this one is command spacing, and they happen to agree today.
    /// </summary>
    private static readonly TimeSpan SdLogStartCommandSpacing = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Maximum number of retry attempts for SD card list operations that receive transient
    /// SCPI errors (e.g., -200 Execution error) due to interface-switch timing.
    /// </summary>
    private const int SD_LIST_MAX_RETRIES = 1;

    /// <summary>
    /// How many times a listing, storage query or download asks again after the device answered
    /// "No SD Card Detected", before reporting the card absent (#896). Recheck <c>n</c> waits
    /// <c>n</c> × <see cref="ISdCardOperationHost.SdNoCardRecheckDelay"/>, so the three cover
    /// 1 + 2 + 3 = 6 s.
    /// </summary>
    /// <remarks>
    /// The firmware answers presence from its last card-detect poll. That poll runs once a
    /// second, and once every 5 s after ten polls in a row see no card. Firmware v3.9.0 starts a
    /// fresh poll as it answers, so the first recheck sees the real state. Older supported
    /// firmware does not: its answer can stay stale until the next scheduled poll, up to 5 s
    /// later. Six seconds covers that and the card's start-up. A card that is really absent is
    /// reported about 6 s later, on an SD call only.
    /// </remarks>
    private const int SD_NO_CARD_MAX_RECHECKS = 3;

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

    /// <summary>
    /// Most <c>SYSTem:ERRor?</c> reads spent draining the queue before or after an <c>SD:GET</c>.
    /// The firmware's queue holds 17 entries (<c>scpi_error_queue_data[17]</c>), so 18 reads
    /// always reach "No error" on a full queue.
    /// </summary>
    private const int SdGetErrorQueueDrainCap = 18;

    /// <summary>
    /// How long the read of the error queue after an SD log start waits for its first reply.
    /// </summary>
    /// <remarks>
    /// The firmware answers nothing until it has finished the start, and the start waits for the
    /// card: up to 5 s for the log file to open, then, once it has resized its buffers, up to 5 s
    /// more for the file to reopen (<c>SCPI_StartStreaming</c>). A refusal is queued at the end of
    /// that wait, so a read that gave up after the usual second would miss it (issue #1086). A
    /// healthy start answers well within it, and the read ends as soon as it does.
    /// </remarks>
    private static readonly TimeSpan SdLogStartErrorReplyTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How many times an SD log start reads the error queue to empty it before the start, when a
    /// read gets no reply or stops before "No error".
    /// </summary>
    private const int SdLogStartQueueReadAttempts = 2;

    /// <summary>
    /// The text <see cref="GetSdCardListError"/> recognizes as a missing card.
    /// </summary>
    private const string NoSdCardMarker = "No SD Card Detected";

    /// <summary>
    /// libscpi's <c>SCPI_ERROR_HARDWARE_MISSING</c>: the code strict-SCPI firmware queues for a
    /// missing card (daqifi-nyquist-firmware#1274), in place of today's
    /// <see cref="NoSdCardMarker"/> text and its <c>-200</c>. A bare <c>-200</c> is not read as
    /// "no card": it stays a generic failure (issue #1145).
    /// </summary>
    private const int ScpiErrorCodeHardwareMissing = -241;

    /// <summary>
    /// The firmware prefixes this text with <c>[Error:n]</c>, which the SCPI classifiers
    /// do not recognize, so directory errors need a substring match.
    /// </summary>
    private const string DirectoryOpenFailureMarker = "Failed to open directory";

    /// <summary>
    /// Inactivity window that ends the SD listing text exchange, in milliseconds.
    /// </summary>
    /// <remarks>
    /// Deliberately longer than the 250ms default. The listing is only accepted once its
    /// end-of-listing terminator has been seen (see <see cref="GetSdCardFilesAsync"/>), and the
    /// terminator can trail the last listing line by more than the default window — the firmware
    /// walks the directory tree between chunks, and a congested WiFi link adds its own gaps. With
    /// the default, a merely-slow terminator would read as a missing one and fail a listing that
    /// was about to complete.
    /// </remarks>
    private static readonly TimeSpan SdListCompletionTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// libscpi's <c>SCPI_ERROR_UNDEFINED_HEADER</c> — the code the firmware returns for a
    /// command it doesn't recognize (e.g. a command that postdates the connected firmware).
    /// This is the wire-level signal behind the <see cref="FeatureNotSupportedException"/>
    /// backstop (ADR 0001, docs/adr/0001-firmware-feature-gating.md).
    /// </summary>
    private const int ScpiErrorCodeUndefinedHeader = -113;

    /// <summary>libscpi's <c>SCPI_ERROR_EXECUTION_ERROR</c>.</summary>
    private const int ScpiErrorCodeExecutionError = -200;

    /// <summary>libscpi's <c>SCPI_ERROR_SETTINGS_CONFLICT</c>.</summary>
    private const int ScpiErrorCodeSettingsConflict = -221;

    /// <summary>
    /// How long <c>SYSTem:STORage:SD:PROTect</c> may take to answer, in milliseconds. The
    /// firmware holds its reply for up to two seconds (<c>SCPI_SD_PROTECT_APPLY_MS</c>) while it
    /// waits for the SD driver to drop the card for re-initialization, and only then reports a
    /// change it could not apply; the rest is margin for a WiFi link.
    /// </summary>
    private static readonly TimeSpan SdProtectResponseTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long <see cref="SetSdCardCrcProtectionAsync"/> keeps trying to mount the card after the
    /// device has accepted a change, before it reports <see cref="SdCardCrcProtectionResult.Pending"/>.
    /// </summary>
    /// <remarks>
    /// The device applies a change by dropping the card, and picks it up again at its next
    /// card-detect poll, about a second later (measured on firmware v3.9.0: unmountable for
    /// 0.5–1.0 s). Several polls' worth, so one slow init does not read as a card that never
    /// came back.
    /// </remarks>
    private static readonly TimeSpan SdProtectCardReadyTimeout = TimeSpan.FromSeconds(4);

    /// <summary>
    /// How long <see cref="FormatSdCardAsync"/> waits between two <c>SYSTem:STORage:SD:FORmat?</c>
    /// queries while the device formats the card.
    /// </summary>
    private static readonly TimeSpan SdFormatPollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// How long <see cref="FormatSdCardAsync"/> waits for the device to report the format finished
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

    private readonly ISdCardOperationHost _host;

    /// <summary>
    /// The last listing, with the connection (<see cref="_connectionGeneration"/>) it was read on.
    /// Replaced wholesale, never mutated, so a reader's snapshot is consistent. Only a listing from
    /// the connection that is up now is used to resolve a name or look up a size: after a
    /// reconnect the card may be another board's, or have changed (Codex review on #1206).
    /// </summary>
    private SdCardListing _sdCardListing = new(0, Array.Empty<SdCardFileInfo>());

    /// <summary>A listing and the connection generation it was read on.</summary>
    private sealed record SdCardListing(int Generation, IReadOnlyList<SdCardFileInfo> Files);

    /// <summary>
    /// Caches <paramref name="files"/> as the listing read on <paramref name="generation"/>. A
    /// result that arrives after a listing from a later connection was cached does not replace it.
    /// </summary>
    private void CacheListing(int generation, IReadOnlyList<SdCardFileInfo> files)
    {
        var next = new SdCardListing(generation, files);
        var current = Volatile.Read(ref _sdCardListing);
        while (current.Generation <= generation)
        {
            var seen = Interlocked.CompareExchange(ref _sdCardListing, next, current);
            if (ReferenceEquals(seen, current))
            {
                return;
            }

            current = seen;
        }
    }

    /// <summary>
    /// The cached listing if it was read on <paramref name="generation"/>; otherwise empty, so a
    /// name is sent as the caller gave it and a size is unknown.
    /// </summary>
    private IReadOnlyList<SdCardFileInfo> ListingFor(int generation)
    {
        var listing = Volatile.Read(ref _sdCardListing);
        return listing.Generation == generation ? listing.Files : Array.Empty<SdCardFileInfo>();
    }

    /// <summary>
    /// Admits one SD download at a time. A download that hits its deadline is ABANDONED, not
    /// stopped — its worker can still be parked in native I/O holding the transport stream —
    /// so the gate is released only when that worker actually finishes, however long that
    /// takes. Without it, a caller retrying against a device that stays wedged (an "import
    /// all" loop, say) would start a second reader on the same stream, which is the framing
    /// corruption <see cref="DaqifiDevice"/> already refuses to risk when restarting its
    /// reader, and would stack another permanently blocked thread each time (#399).
    /// </summary>
    /// <remarks>
    /// Deliberately not disposed: we only ever wait on it and release it, never <see cref="SemaphoreSlim.AvailableWaitHandle"/>,
    /// so there is no handle to release — and an abandoned worker may release this long after
    /// the device is disposed, which would otherwise fault a continuation nobody observes.
    /// </remarks>
    private readonly SemaphoreSlim _sdDownloadGate = new(1, 1);

    /// <summary>
    /// Set while a download that its caller cancelled holds <see cref="_sdDownloadGate"/> and has
    /// not unwound, which it normally does within one read.
    /// </summary>
    private volatile bool _cancelledDownloadUnwinding;

    /// <summary>
    /// Set while the download that holds <see cref="_sdDownloadGate"/> reads the rest of a file it
    /// gave up. That is known to end, so the next download waits for it.
    /// </summary>
    private volatile bool _discardingRestOfFile;

    /// <summary>How long the next download gives a cancelled one to notice that it was cancelled.</summary>
    private static readonly TimeSpan CancelledDownloadGrace = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long the caller of a download that failed on this side, such as on a full disk, waits
    /// while the rest of the file is read. After it, the failure is reported and the reading goes on.
    /// </summary>
    private static readonly TimeSpan FailedDownloadGrace = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Takes <see cref="_sdDownloadGate"/>, waiting only for a cancelled download that is unwinding.
    /// </summary>
    /// <returns><c>false</c> when the gate is held by a download that is not known to end.</returns>
    private async Task<bool> TryEnterDownloadGateAsync(TimeSpan budget, CancellationToken cancellationToken)
    {
        if (_sdDownloadGate.Wait(0))
        {
            return true;
        }

        if (_cancelledDownloadUnwinding
            && await _sdDownloadGate.WaitAsync(CancelledDownloadGrace, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        return _discardingRestOfFile
            && await _sdDownloadGate.WaitAsync(budget, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Completed by <see cref="OnConnectionEnded"/> when the device's connection ends, for the
    /// download that holds <see cref="_sdDownloadGate"/> right now; <c>null</c> when none does
    /// (#1102).
    /// </summary>
    /// <remarks>
    /// Published and cleared only by <see cref="RunWithHardDeadlineAsync"/>, inside its hold on
    /// the gate, so there is at most one. Written and read with full fences on both sides: the
    /// download publishes it and then reads the connection state, the device writes the state and
    /// then reads this, so at least one of them sees the other and a drop in between is never
    /// missed. Its continuations run asynchronously, because it is completed on whatever thread
    /// reported the drop, inside the device's state change.
    /// </remarks>
    private TaskCompletionSource? _downloadConnectionEnded;

    /// <summary>
    /// Counts the connections this object has outlived: moved on each time the device's
    /// connection ends. A download reads it before its connection check and sends nothing once it
    /// has moved, so a disconnect and reconnect during the call never sends the GET, or anything
    /// else, to the replacement board (owner review on #1135). A format is bound by it too: a
    /// stream a format paused on one connection is resumed only on that connection, and a format
    /// left <see cref="SdBusMode.FormatUnfinished"/> is resolved on a later connection only when the
    /// board then up is the one that was formatting (owner review on #1138).
    /// </summary>
    private int _connectionGeneration = 1;

    /// <summary>
    /// Tells a download in flight that the device's connection has ended, so it fails within
    /// about a second instead of at its idle timeout or deadline (#1102). Called by the device on every move to a
    /// state without a session. Cheap and non-blocking: it only moves a counter and completes a signal.
    /// </summary>
    /// <remarks>
    /// The counter moves first, with a full fence, so a download that publishes its signal after
    /// this read finds the new generation instead.
    /// </remarks>
    internal void OnConnectionEnded()
    {
        // The signal is swapped before the counter moves, so a binding that reads the counter and
        // then the signal never takes an older connection's signal for a newer connection (#1151).
        var ended = Interlocked.Exchange(ref _connectionEndedSignal, new CancellationTokenSource());
        Interlocked.Increment(ref _connectionGeneration);
        Interlocked.CompareExchange(ref _downloadConnectionEnded, null, null)?.TrySetResult();

        // Asynchronously: the operations it wakes must not resume on the thread reporting the
        // drop, inside the device's state change. Never disposed, for the reason
        // _sdDownloadGate is not: there is no handle, and no timer, to release.
        _ = ended.CancelAsync();
    }

    /// <summary>
    /// Cancelled when the current connection ends, and then replaced for the next one. A list,
    /// delete, storage query or CRC change links its waits to it, so a drop wakes an exchange
    /// that would otherwise sit out its response timeout (#1151).
    /// </summary>
    private CancellationTokenSource _connectionEndedSignal = new();

    /// <summary>
    /// Binds an SD operation to the connection that is up now: see <see cref="SdOperationConnection"/>.
    /// Taken before the operation's connection check, as the download reads its generation, so a
    /// connection that ends anywhere after it is seen.
    /// </summary>
    private SdOperationConnection BindToConnection(CancellationToken cancellationToken) => new(this, cancellationToken);

    /// <summary>
    /// The connection a list, delete, storage query or CRC change started on (#1151), as
    /// <c>_connectionGeneration</c> counts them, the same counter the download is bound by (#1135).
    /// </summary>
    /// <remarks>
    /// Every command such an operation sends goes through <see cref="Send"/> or a check of
    /// <see cref="EnsureCurrent"/> right before it, so once the connection is replaced nothing
    /// more reaches the replacement board: no delete, no listing, no bus switch or restore, and no
    /// stream restart. Its waits use <see cref="Token"/>, which is also cancelled when the
    /// connection ends, so a drop ends the operation at once instead of at its response timeout;
    /// <see cref="IsLostConnection"/> tells that apart from the caller's own cancellation.
    /// </remarks>
    private sealed class SdOperationConnection : IDisposable
    {
        private readonly SdCardOperations _owner;
        private readonly CancellationToken _callerToken;
        private readonly CancellationTokenSource _linked;

        internal SdOperationConnection(SdCardOperations owner, CancellationToken callerToken)
        {
            _owner = owner;
            _callerToken = callerToken;

            // The counter first, then the signal: OnConnectionEnded swaps the signal before it
            // moves the counter, so the signal read here belongs to this connection or a later one,
            // never an earlier one that is already cancelled.
            Generation = Volatile.Read(ref owner._connectionGeneration);
            var ended = Volatile.Read(ref owner._connectionEndedSignal);
            _linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, ended.Token);
        }

        /// <summary>The connection generation this operation started on.</summary>
        internal int Generation { get; }

        /// <summary>The caller's token, also cancelled when a connection ends.</summary>
        internal CancellationToken Token => _linked.Token;

        /// <summary>Whether the connection this operation started on is still the one up.</summary>
        internal bool IsCurrent => Volatile.Read(ref _owner._connectionGeneration) == Generation;

        /// <summary>Throws <see cref="DeviceNotConnectedException"/> once the connection was replaced or ended.</summary>
        internal void EnsureCurrent()
        {
            if (!IsCurrent)
            {
                throw Lost(null);
            }
        }

        /// <summary>Sends <paramref name="message"/>, but only on the connection this operation started on.</summary>
        internal void Send(IOutboundMessage<string> message)
        {
            EnsureCurrent();
            _owner._host.Send(message);
        }

        /// <summary>
        /// True when <see cref="Token"/> was cancelled by the connection ending rather than by the
        /// caller, so the cancellation is reported as the lost connection it is.
        /// </summary>
        internal bool IsLostConnection(OperationCanceledException exception) =>
            !_callerToken.IsCancellationRequested && !IsCurrent;

        /// <summary>The error an operation ends with when its connection is gone.</summary>
        internal DeviceNotConnectedException Lost(Exception? innerException) =>
            new("The connection this SD card operation started on ended before the operation finished; nothing more was sent to the device.", innerException);

        public void Dispose() => _linked.Dispose();
    }

    /// <summary>
    /// Ends a download whose connection was replaced before it could send: nothing goes to the
    /// replacement board, and the caller gets the same lost-connection error as a drop mid-transfer.
    /// </summary>
    /// <param name="connection">The generation the download read at its start.</param>
    /// <param name="fileName">The file being downloaded, for the exception.</param>
    /// <param name="bytesReceived">How much of the file had arrived, for the exception.</param>
    private void ThrowIfDownloadConnectionReplaced(int connection, string fileName, long bytesReceived)
    {
        if (Volatile.Read(ref _connectionGeneration) != connection)
        {
            throw SdCardTransferStalledException.ForLostConnection(fileName, bytesReceived);
        }
    }

    /// <summary>
    /// Runs one <see cref="SetSdCardCrcProtectionAsync"/> at a time, from the set to the end of
    /// its confirmation. The device keeps one setting, so an opposite call that got in while this
    /// one waited for the card would leave the card in the other mode, and this call's mount
    /// would look like its own change arriving.
    /// </summary>
    /// <remarks>
    /// An SD log start takes it too, around its claim on the bus, so a start can never land
    /// between a change's log check and its defensive stream stop, which would end the new log.
    /// A start that arrives during a change waits for the change to be confirmed.
    /// Not disposed, for the reason <see cref="_sdDownloadGate"/> is not.
    /// </remarks>
    private readonly SemaphoreSlim _sdProtectGate = new(1, 1);

    /// <summary>
    /// Who has the SPI bus that the LAN module and the SD card share, as far as the commands
    /// this class has sent can tell (issue #941).
    /// </summary>
    private enum SdBusMode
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
    /// The one record of the bus mode, a <see cref="SdBusMode"/> held as an <see cref="int"/>
    /// so it can be swapped atomically. Before this the mode existed only as the order of the
    /// <c>Send</c> calls, so a start sequence that was part-way through, or had stopped
    /// part-way, looked exactly like an idle device (issue #941).
    /// </summary>
    /// <remarks>
    /// Written only by the transition methods: <see cref="PrepareSdInterface"/>,
    /// <see cref="PrepareWifiInterface"/>, <see cref="ClaimBus"/>,
    /// <see cref="StartSdCardLoggingAsync"/>, <see cref="TryEndLoggingSessionFrom"/>,
    /// <see cref="IsBusHeldByLog"/>, and for a format <see cref="FormatSdCardAsync"/>,
    /// <see cref="ResolveUnfinishedFormatAsync"/> and <see cref="ReleaseBusAfterFormat"/>.
    /// <para>
    /// Remaining limit: the file operations check this at their guard and only record
    /// <see cref="SdBusMode.SdBorrowed"/> when their bus switch goes out, so a log start that
    /// arrives between the two is still admitted. And <see cref="SdBusMode.SdBorrowed"/> is
    /// not something a start can be refused on: a borrow is not always handed back (a device
    /// that drops mid-operation, an abandoned download, a caller's own
    /// <see cref="PrepareSdInterface"/>), so refusing on it could refuse logging for
    /// the rest of the connection.
    /// </para>
    /// </remarks>
    private int _busMode = (int)SdBusMode.LanActive;

    private SdBusMode BusMode => (SdBusMode)Volatile.Read(ref _busMode);

    /// <summary>
    /// Moves the bus mode to <paramref name="to"/> only if it is <paramref name="from"/>, so a
    /// borrow or a restore never overwrites the record of a log that owns the bus. The only way
    /// the mode changes: every transition names the mode it expects to leave.
    /// </summary>
    private bool MoveBusMode(SdBusMode from, SdBusMode to) =>
        Interlocked.CompareExchange(ref _busMode, (int)to, (int)from) == (int)from;

    /// <summary>
    /// Takes the bus for a log start, or refuses when a log already has it. The start goes
    /// through the same gate it puts in front of every other SD operation: without this a
    /// second start was admitted during the first, and if it was then cancelled or failed, its
    /// cleanup sent the stop sequence and ended the first caller's recording (issue #941).
    /// </summary>
    /// <exception cref="SdCardBusyException">A log is starting, recording or stopping.</exception>
    private void ClaimBusForLogStart() => ClaimBus(SdBusMode.LogStarting);

    /// <summary>
    /// Moves the bus from <see cref="SdBusMode.LanActive"/> or <see cref="SdBusMode.SdBorrowed"/>
    /// to <paramref name="claim"/>, or refuses when a log or a format already has it.
    /// </summary>
    /// <returns>The mode the bus was claimed from, for a claim that has to be given back.</returns>
    /// <exception cref="SdCardBusyException">A log or a format has the bus.</exception>
    private SdBusMode ClaimBus(SdBusMode claim)
    {
        while (true)
        {
            if (IsBusHeld())
            {
                throw new SdCardBusyException(Array.Empty<string>());
            }

            // Compare-exchange from the mode just read, so two starts racing here cannot both
            // win: the loser re-reads, finds LogStarting and is refused.
            var current = BusMode;
            if (current is SdBusMode.LanActive or SdBusMode.SdBorrowed
                && MoveBusMode(current, claim))
            {
                return current;
            }
        }
    }

    /// <summary>
    /// True while a log (see <see cref="IsBusHeldByLog"/>) or a format owns the bus. The guard
    /// every SD operation refuses on.
    /// </summary>
    private bool IsBusHeld() =>
        IsBusHeldByLog() || BusMode is SdBusMode.Formatting or SdBusMode.FormatUnfinished;

    /// <summary>
    /// How many file operations (list, delete, download, storage query, CRC change) are between
    /// their guard and their end. A format refuses while any is, so an operation already past its
    /// guard (a list waiting out a "no card" recheck, say) cannot switch the bus away from a format
    /// that started during it, or resume a stream under it (owner review on #1138).
    /// </summary>
    private int _fileOperationsInFlight;

    /// <summary>
    /// The guard of a file operation: counts it in flight, then refuses if a log or a format holds
    /// the bus. Counted first and checked second, while a format claims first and checks the count
    /// second, both with full fences, so of a file operation and a format that race, at least one
    /// sees the other and refuses.
    /// </summary>
    /// <returns>The lease to dispose when the operation is over, its stream resume included.</returns>
    /// <exception cref="SdCardBusyException">A log or a format has the bus.</exception>
    private FileOperationLease EnterFileOperation()
    {
        Interlocked.Increment(ref _fileOperationsInFlight);

        if (IsBusHeld())
        {
            Interlocked.Decrement(ref _fileOperationsInFlight);
            throw new SdCardBusyException(Array.Empty<string>());
        }

        return new FileOperationLease(this);
    }

    /// <summary>Ends what <see cref="EnterFileOperation"/> counted.</summary>
    private readonly struct FileOperationLease : IDisposable
    {
        private readonly SdCardOperations _owner;

        internal FileOperationLease(SdCardOperations owner) => _owner = owner;

        public void Dispose() => Interlocked.Decrement(ref _owner._fileOperationsInFlight);
    }

    /// <summary>A serial number a status message reported, and the connection it arrived on.</summary>
    private sealed record IdentifiedBoard(string SerialNumber, int Connection);

    /// <summary>The last serial number a status message reported, with its connection.</summary>
    private IdentifiedBoard? _identifiedBoard;

    /// <summary>
    /// Called by the device when a status message reports a serial number. Only a serial number
    /// reported on the current connection identifies the board now up: the device's cached
    /// <see cref="DeviceMetadata.SerialNumber"/> still names the previous board after a reconnect,
    /// until the new board's first status arrives (owner review on #1138).
    /// </summary>
    /// <param name="serialNumber">The reported serial number.</param>
    /// <param name="readOn">
    /// The connection (<see cref="ConnectionGeneration"/>) the status was read on, or
    /// <see langword="null"/> for the current one. A status read on a connection that has since
    /// ended is dropped: its callback can run after a reconnect, and taken as the new
    /// connection's identity it would hand the new board an unfinished format's cleanup (Codex
    /// review on #1138).
    /// </param>
    internal void OnBoardIdentified(string serialNumber, int? readOn = null)
    {
        var current = Volatile.Read(ref _connectionGeneration);
        if (readOn is { } connection && connection != current)
        {
            return;
        }

        Volatile.Write(ref _identifiedBoard, new IdentifiedBoard(serialNumber, current));
    }

    /// <summary>The connection that is up now, as <see cref="OnConnectionEnded"/> counts them.</summary>
    internal int ConnectionGeneration => Volatile.Read(ref _connectionGeneration);

    /// <summary>The serial number reported on <paramref name="connection"/>, or <see langword="null"/> when none has been.</summary>
    private string? BoardIdentifiedOn(int connection) =>
        Volatile.Read(ref _identifiedBoard) is { } board && board.Connection == connection
            ? board.SerialNumber
            : null;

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
    private bool IsBusHeldByLog()
    {
        // The mode is read before the session flag. Read the other way round, a flag read while a
        // start was still in LogStarting (session not begun yet) could be followed by that start
        // reaching Logging, and the release below would then free the bus under a live recording.
        if (BusMode == SdBusMode.Logging && !_host.IsLoggingToSdCard)
        {
            MoveBusMode(SdBusMode.Logging, SdBusMode.LanActive);
        }
        else if (BusMode is var released and (SdBusMode.LanActive or SdBusMode.SdBorrowed) && _host.IsLoggingToSdCard)
        {
            MoveBusMode(released, SdBusMode.Logging);
        }

        return BusMode is SdBusMode.LogStarting or SdBusMode.Logging or SdBusMode.LogEnding;
    }

    internal SdCardOperations(ISdCardOperationHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    /// <summary>
    /// The clock every settle delay, budget and deadline here is measured on (issue #637).
    /// </summary>
    /// <remarks>
    /// Read through the host on each access rather than captured in the constructor, for the
    /// same reason the two SD timeouts are: the device owns it, and a test that swaps it must
    /// reach a collaborator that was built during the device's own construction.
    /// </remarks>
    private TimeProvider Clock => _host.TimeProvider;

    /// <summary>
    /// How long to wait after switching the shared SPI bus between the LAN and the SD card.
    /// The SD card and LAN share that bus, so the firmware needs a settle period to complete
    /// the interface switch before it will answer further commands.
    /// </summary>
    /// <remarks>
    /// Read through the host on each access, for the same reason <see cref="Clock"/> and the two
    /// SD timeouts are: the device owns it, and a test that shortens it must reach a collaborator
    /// that was built during the device's own construction.
    /// </remarks>
    private TimeSpan SdInterfaceSettleDelay => _host.SdInterfaceSettleDelay;

    /// <inheritdoc cref="ISdCardOperationHost.SdNoCardRecheckDelay"/>
    private TimeSpan SdNoCardRecheckDelay => _host.SdNoCardRecheckDelay;

    /// <inheritdoc cref="ISdCardOperations.SdCardFiles" />
    internal IReadOnlyList<SdCardFileInfo> SdCardFiles => Volatile.Read(ref _sdCardListing).Files;

    /// <summary>
    /// Prepares the SD-card interface for a file operation. Over USB the LAN interface is
    /// disabled first to free the shared SPI bus for the SD card. Over WiFi/TCP (firmware
    /// &gt;= v3.7.0, #598/#599) the LAN interface MUST stay enabled — the Harmony SPI driver
    /// arbitrates SD/WiFi transactions on the shared bus, and the SD reply routes back over the
    /// very TCP channel that requested it, so disabling LAN would drop the control channel
    /// mid-operation. Only the SD subsystem is enabled in that case.
    /// </summary>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    internal void PrepareSdInterface() => PrepareSdInterfaceGuarded(beforeEachSend: null);

    /// <summary>
    /// <see cref="PrepareSdInterface"/>, calling <paramref name="beforeEachSend"/> ahead of each of
    /// its commands. A download passes its connection check, which throws once the connection it
    /// started on was replaced, so the rest of the switch never reaches the replacement board
    /// (owner review on #1135).
    /// </summary>
    private void PrepareSdInterfaceGuarded(Action? beforeEachSend)
    {
        // The download's check comes before the generic one, so a link that dropped before the
        // switch reads as the download's lost connection, with its file name and byte count,
        // rather than as a bare DeviceNotConnectedException.
        beforeEachSend?.Invoke();
        _host.EnsureConnected();

        if (_host.IsUsbConnection)
        {
            beforeEachSend?.Invoke();
            _host.Send(ScpiMessageProducer.DisableNetworkLan);
        }

        beforeEachSend?.Invoke();
        _host.Send(ScpiMessageProducer.EnableStorageSd);

        MoveBusMode(SdBusMode.LanActive, SdBusMode.SdBorrowed);
    }

    /// <summary>
    /// Restores the interface after an SD-card file operation. The SD subsystem is disabled in
    /// both cases. Over USB the LAN interface is re-enabled (it was disabled by
    /// <see cref="PrepareSdInterface"/>). Over WiFi/TCP the LAN was never disabled, so it is
    /// left alone — re-enabling it would re-initialize the WiFi module and drop the connection.
    /// </summary>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    internal void PrepareWifiInterface() => PrepareWifiInterfaceGuarded(beforeEachSend: null);

    /// <summary>
    /// <see cref="PrepareWifiInterface"/>, calling <paramref name="beforeEachSend"/> ahead of each
    /// of its commands, as <see cref="PrepareSdInterfaceGuarded"/> does for the switch the other way.
    /// </summary>
    private void PrepareWifiInterfaceGuarded(Action? beforeEachSend)
    {
        beforeEachSend?.Invoke();
        _host.EnsureConnected();

        beforeEachSend?.Invoke();
        _host.Send(ScpiMessageProducer.DisableStorageSd);

        if (_host.IsUsbConnection)
        {
            beforeEachSend?.Invoke();
            _host.Send(ScpiMessageProducer.EnableNetworkLan);
        }

        MoveBusMode(SdBusMode.SdBorrowed, SdBusMode.LanActive);
    }

    /// <summary>
    /// Applies the transport predicate for an SD-card operation that drives the card while the
    /// link is active (LIST / GET / DELETE and the storage-space query). Over USB (serial) these
    /// are available on all SD-capable firmware and are not gated. Over WiFi/TCP they are gated
    /// on <see cref="DeviceFeature.SdFileTransferOverWifi"/>, which
    /// <see cref="DaqifiDevice.EnsureSupported"/> resolves against the requirement table
    /// (ADR 0001) — pre-empting a command the firmware cannot service over WiFi, which would
    /// otherwise stall on the shared SPI bus.
    /// </summary>
    /// <remarks>
    /// This is only the transport half of the gate: which feature applies depends on the active
    /// transport, but whether the device has that feature is the seam's answer, not this
    /// method's.
    /// </remarks>
    /// <exception cref="FeatureNotSupportedException">
    /// Thrown when the active transport is not USB and the device does not support
    /// <see cref="DeviceFeature.SdFileTransferOverWifi"/>.
    /// </exception>
    private void EnsureSdFileTransferSupportedOnTransport()
    {
        if (_host.IsUsbConnection)
        {
            return;
        }

        _host.EnsureSupported(DeviceFeature.SdFileTransferOverWifi);
    }

    /// <summary>
    /// Retrieves the list of files stored on the device's SD card.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>A task that represents the asynchronous operation, containing the list of files.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    /// <exception cref="SdCardNotPresentException">Thrown when no SD card is installed in the device.</exception>
    /// <exception cref="SdCardFilesystemException">Thrown when the SD card filesystem cannot satisfy the request (corrupt card, unreadable directory).</exception>
    /// <exception cref="SdCardOperationException">Thrown when the device returned an SCPI error that did not match a more specific condition. Empty directories return an empty list rather than throwing.</exception>
    /// <exception cref="SdCardListIncompleteException">
    /// Thrown when the listing cannot be trusted as complete — the <c>SYSTem:ERRor?</c> terminator
    /// never came back, or the device's <c>__END_OF_LIST__</c> marker reported the walk as
    /// incomplete or failed, or a required marker was missing.
    /// </exception>
    /// <remarks>
    /// <para>
    /// An empty directory produces no file lines. Firmware before #794 sends nothing else, so a lost
    /// or truncated reply is byte-for-byte indistinguishable from a healthy empty card; current
    /// firmware adds an end-of-listing marker, but a missing marker is also what a truncated reply
    /// looks like, so the marker alone cannot prove the device answered. Core closes that gap by
    /// appending a <c>SYSTem:ERRor?</c> query to the same text exchange: the transport delivers in
    /// order and the firmware does not process the next command until the listing has been handed
    /// to the output. The terminator proves the listing reply arrived, even when the device
    /// stopped walking the directory early. Its absence means the response is incomplete.
    /// </para>
    /// <para>
    /// The terminator is only meaningful if it cannot be confused with a late reply to an
    /// earlier command, so two things guard that boundary: the text exchange discards whatever
    /// was already in flight when it opened, and this method's SPI-bus switch and settle delay
    /// run as the exchange's prepare phase, ahead of that boundary, leaving the exchange with no
    /// internal gap for a stale reply to slip into.
    /// </para>
    /// <para>
    /// The terminator's error code classifies a reply only when the listing carries no entries
    /// and no in-band error: <c>-241</c> is no card, any other code a failed listing (issue
    /// #1145; strict-SCPI firmware says nothing else). The queue it pops can hold entries left by
    /// earlier commands, so the code is never held against a listing that has entries, and a
    /// failed listing is read again before it is reported. Note the side effect this implies — each listing consumes one
    /// entry from the device's SCPI error queue, so a
    /// <see cref="DaqifiDevice.DrainErrorQueueAsync"/> run afterwards will not see the entry
    /// this listing generated.
    /// </para>
    /// <para>
    /// A reply the terminator closed is then read for the device's own end-of-listing marker
    /// (<c>__END_OF_LIST__</c>, firmware #794). <c>OK</c> is a finished walk. <c>FAILED</c>,
    /// <c>INCOMPLETE</c>, and any other status word —
    /// <see cref="SdCardFileListParser.GetListingStatus"/> treats an unrecognized word as
    /// incomplete — throw <see cref="SdCardListIncompleteException"/> for the same reason a
    /// missing terminator does: the list must not be cached as the answer to whether a file is
    /// on the card.
    /// </para>
    /// <para>
    /// No marker at all is read against <see cref="DeviceFeature.SdListingEndMarker"/>. Below
    /// firmware v3.8.0 the device never emits one, so its absence says nothing and is not an
    /// error — the terminator already showed the exchange completed. At v3.8.0 and above the
    /// device does emit one, in the same reply and ahead of the terminator, so a reply that
    /// closed without a marker is a walk that never reached its own end: the listing path
    /// retries it once and then raises <see cref="SdCardListIncompleteException"/> rather than
    /// hand back the entries it did get as the card's contents. Specific errors such as a
    /// missing card or an unreadable directory take precedence. An error alongside entries
    /// cannot stand in for the missing marker (#887, #1180).
    /// </para>
    /// <para>
    /// A "No SD Card Detected" answer is asked again up to three times, over about 6 s, before
    /// <see cref="SdCardNotPresentException"/> is thrown. The firmware answers it from its last
    /// card-detect poll, which can be up to 5 s out of date on firmware before v3.9.0; the first
    /// query of a session would otherwise report a card that is there as missing (#896).
    /// </para>
    /// </remarks>
    internal async Task<IReadOnlyList<SdCardFileInfo>> GetSdCardFilesAsync(CancellationToken cancellationToken = default)
    {
        // Bound to the connection that is up now, before the connection check (#1151).
        using var connection = BindToConnection(cancellationToken);
        _host.EnsureConnected();

        // Refuse while a logging session is running, the same as the sibling operations above and
        // below (storage query, delete, both downloads). Without this the listing ended the
        // recording: it stops the stream, and its LAN restore sends SD:ENAble 0, which the
        // firmware treats as a release of the card from streaming
        // (SCPIStorageSD.c, Streaming_SdInterfaceReleased). The stream was then resumed, but no
        // longer to the card, while IsLoggingToSdCard still reported true — a call that reads
        // like a query silently threw away the rest of the capture (closes #851).
        //
        // Refusing is the only side-effect-free answer. Skipping the SD:ENAble pair does not make
        // a listing safe: both branches of the firmware's SD:ENAble handler set the SD manager
        // mode to NONE, which tears down a write session, and SD:LIST? is answered with -200
        // while the manager is busy. So there is no command order that lists during a session
        // without ending it.
        //
        // A format that is still running holds the card the same way (#941).
        await ResolveUnfinishedFormatAsync(cancellationToken).ConfigureAwait(false);

        using var fileOperation = EnterFileOperation();

        EnsureSdFileTransferSupportedOnTransport();

        cancellationToken.ThrowIfCancellationRequested();

        connection.EnsureCurrent();
        var wasStreaming = PauseStreamingForSdOperation();

        try
        {
            SdListVerdict verdict = default;
            var transientRetries = 0;
            var noCardRechecks = 0;
            TimeSpan? delayBeforeNextAttempt = null;

            // A SCPI error here is often a transient timing issue, and an unterminated response
            // can be a one-off stall, so both are retried SD_LIST_MAX_RETRIES times after an
            // additional settle delay before being surfaced. A "no card" answer has its own,
            // longer schedule (SD_NO_CARD_MAX_RECHECKS): it can be the firmware's stale
            // card-detect poll, which a 100 ms retry is too soon to outlast (#896).
            while (true)
            {
                if (delayBeforeNextAttempt is { } delay)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    await Task.Delay(delay, Clock, connection.Token).ConfigureAwait(false);
                }

                // The SPI bus switch and its settle wait run as the exchange's prepare phase, and
                // the restore as its finalize phase: both inside the exchange lock, so a competing
                // text exchange can neither restore the LAN interface between the switch and the
                // LIST nor slip in between the LIST and the restore. The prepare also sits ahead of
                // the stale-line boundary, so its settle wait does not become a window in which a
                // late reply to an earlier command could pass for this listing's terminator.
                // Querying the card too soon after the switch makes the device answer -200
                // (Execution error), so the wait itself is not optional.
                //
                // Each attempt therefore leaves the bus back on LAN, including across the retry
                // delay above — the pairing is per exchange rather than per call so that gap, which
                // is outside the lock, is not one in which the device sits switched to the card.
                // The error queue is read empty first, so the terminator's code is this listing's
                // own (issue #1145).
                var exchange = await ExecuteSdExchangeAfterDrainAsync(
                    connection,
                    () =>
                    {
                        connection.Send(ScpiMessageProducer.GetSdFileList);

                        // End-of-listing terminator — see this method's remarks. Sent inside
                        // the same text exchange so the ordering guarantee holds.
                        connection.Send(ScpiMessageProducer.GetSystemError);
                    },
                    SdListCompletionTimeout).ConfigureAwait(false);

                // One verdict for the reply, from the same method the delete path's relist
                // uses, so the two cannot disagree about what a good listing is (#942). An
                // absent marker is read again for the same reason a SCPI error is:
                // on firmware that emits one it means the directory walk did not finish, and a
                // walk cut short by the shared SPI bus being briefly unavailable is exactly the
                // transient this loop exists for.
                verdict = ClassifySdListReply(exchange);
                if (verdict.Kind == SdListVerdictKind.NoCard)
                {
                    if (noCardRechecks++ < SD_NO_CARD_MAX_RECHECKS)
                    {
                        delayBeforeNextAttempt = SdNoCardRecheckDelay * noCardRechecks;
                        continue;
                    }

                    break;
                }

                if (!verdict.ShouldReadAgain || transientRetries++ >= SD_LIST_MAX_RETRIES)
                {
                    break;
                }

                delayBeforeNextAttempt = SdInterfaceSettleDelay;
            }

            if (verdict.Kind == SdListVerdictKind.DirectoryNotFound)
            {
                // A log directory that is not on the card is an empty card, and that is
                // what this method reports: no files. A new card has no log directory
                // until the first capture writes one, so the old exception made the
                // normal state of a new card look like a fault, and a caller had to
                // catch to learn there was nothing to list (closes #730).
                //
                // Here rather than in ClassifySdListReply, because the verdict has a
                // second caller: DeleteSdCardFileAsync relists in the delete's own
                // exchange, and there the missing directory leaves "is the file I named
                // gone?" unanswered. That caller still needs the exception, so the
                // verdict carries it for both and the read path decides for itself.
                //
                // The verdict already ranks the conditions, so a reply that says both "no
                // SD card" and "no directory" is NoCard and still raises
                // SdCardNotPresentException.
                connection.EnsureCurrent();
                var none = Array.Empty<SdCardFileInfo>();
                CacheListing(connection.Generation, none);
                return none;
            }

            if (!verdict.IsUsable)
            {
                throw verdict.Error!;
            }

            var files = SdCardFileListParser.ParseFileList(verdict.Listing);

            // The listing is the card on the connection this call started on. Once that connection
            // was replaced (during the restore, say) it is not the card on the board now up, so
            // it is neither cached nor returned (#1151).
            connection.EnsureCurrent();
            CacheListing(connection.Generation, files);
            return files;
        }
        catch (OperationCanceledException ex) when (connection.IsLostConnection(ex))
        {
            throw connection.Lost(ex);
        }
        finally
        {
            // Only on the connection the stream was paused on (#1151).
            RestoreStreamingIfNeeded(wasStreaming, connection.EnsureCurrent);
        }
    }

    /// <summary>
    /// Prepare phase shared by the SD card text exchanges: switches the shared SPI bus over to
    /// the card and waits for the firmware to complete the switch.
    /// </summary>
    /// <remarks>
    /// Passed as the <c>prepareAsync</c> phase of
    /// <see cref="DaqifiDevice.ExecuteTextCommandAsync(Action, TimeSpan?, TimeSpan?, Func{CancellationToken, Task}, Func{Task}, bool, CancellationToken)"/>
    /// rather than run
    /// inline, so it executes inside the text-exchange lock — a competing exchange restoring the
    /// LAN interface between the switch and the commands that depend on it would leave them
    /// running against the wrong interface — and ahead of the exchange's stale-line boundary, so
    /// the settle wait cannot be mistaken for a window in which the device was answering.
    /// </remarks>
    private Task PrepareSdInterfaceAndSettleAsync(SdOperationConnection connection, CancellationToken cancellationToken) =>
        PrepareSdInterfaceAndSettleAsync(connection.EnsureCurrent, cancellationToken);

    /// <summary>
    /// <see cref="PrepareSdInterfaceAndSettleAsync(SdOperationConnection, CancellationToken)"/>, with
    /// <paramref name="ensureCurrent"/> run ahead of each command of the switch: the format's own
    /// connection check (owner review on #1138).
    /// </summary>
    private async Task PrepareSdInterfaceAndSettleAsync(Action ensureCurrent, CancellationToken cancellationToken)
    {
        // Each command of the switch is checked against the connection the operation started on,
        // so a replacement board never gets the rest of it (#1151).
        PrepareSdInterfaceGuarded(ensureCurrent);

        // Querying the card too soon after the switch makes the device answer -200
        // (Execution error), so this wait is not optional.
        await Task.Delay(SdInterfaceSettleDelay, Clock, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// One SD card text exchange (bus switch, <paramref name="send"/>, restore), preceded, in the
    /// same exclusive section, by a read of the error queue to "No error" (issue #1145).
    /// </summary>
    /// <remarks>
    /// The SD exchanges end with <c>SYSTem:ERRor?</c>, and strict-SCPI firmware puts a refusal
    /// nowhere else. The queue is FIFO, so its reply is the SD command's own only if nothing was
    /// queued when the command went out: an entry an earlier command left would otherwise be
    /// popped in its place and read as this command's refusal. The drain is a separate exchange,
    /// because exchanges do not nest, so the exclusive section is what keeps another command from
    /// queuing an entry between the two. When the drain does not reach "No error" the queue reply
    /// is not attributed to the command (<see cref="SdExchange.QueueWasEmpty"/>), and only what the
    /// device said in words decides, as before #1145. The drain's own entries are earlier
    /// commands' and are dropped.
    /// <para>
    /// Bound to <paramref name="connection"/> throughout (#1151): every drain query, every command
    /// of the bus switch and the restore, and every command <paramref name="send"/> sends through
    /// <see cref="SdOperationConnection.Send"/> is checked against it first, and the waits use its
    /// token, so a drop ends the exchange at once and a replacement board is sent nothing.
    /// </para>
    /// </remarks>
    private async Task<SdExchange> ExecuteSdExchangeAfterDrainAsync(
        SdOperationConnection connection,
        Action send,
        TimeSpan? completionTimeout)
    {
        IReadOnlyList<string> lines = Array.Empty<string>();
        var queueWasEmpty = false;
        await _host.RunExclusiveAsync(
            async ct =>
            {
                connection.EnsureCurrent();
                queueWasEmpty = await ReadErrorQueueAsync(connection.EnsureCurrent, ct).ConfigureAwait(false) is { ReachedEmpty: true };

                lines = await _host.ExecuteTextCommandAsync(
                    send,
                    responseTimeout: TimeSpan.FromSeconds(3),
                    completionTimeout: completionTimeout,
                    cancellationToken: ct,
                    prepareAsync: prepareCt => PrepareSdInterfaceAndSettleAsync(connection, prepareCt),
                    finalizeAsync: () => RestoreLanInterfaceAsync(connection)).ConfigureAwait(false);
            },
            connection.Token).ConfigureAwait(false);

        return new SdExchange(lines, queueWasEmpty);
    }

    /// <summary>The reply to one SD card exchange, as <see cref="ExecuteSdExchangeAfterDrainAsync"/> gives it.</summary>
    /// <param name="Lines">Every line the exchange returned.</param>
    /// <param name="QueueWasEmpty">
    /// Whether the error queue was read to "No error" just before the exchange, so that the
    /// <c>SYSTem:ERRor?</c> reply ending it belongs to the exchange's own commands.
    /// </param>
    private readonly record struct SdExchange(IReadOnlyList<string> Lines, bool QueueWasEmpty);

    /// <summary>
    /// Finalize phase shared by the SD card text exchanges: hands the shared SPI bus back to the
    /// LAN interface. The mirror of <see cref="PrepareSdInterfaceAndSettleAsync(SdOperationConnection, CancellationToken)"/>.
    /// </summary>
    /// <remarks>
    /// Passed as the <c>finalizeAsync</c> phase of
    /// <see cref="DaqifiDevice.ExecuteTextCommandAsync(Action, TimeSpan?, TimeSpan?, Func{CancellationToken, Task}, Func{Task}, bool, CancellationToken)"/>
    /// rather than run from the caller's own <c>finally</c>, so it holds the same lock
    /// acquisition the matching prepare phase does. Restoring from outside the lock leaves a
    /// window in which a competing exchange runs between this operation's commands and its
    /// restore — the switch serialized, the restore not (#407).
    /// <para>
    /// The connection check keeps a restore off a device that dropped mid-operation, where the
    /// sends would only throw <see cref="DeviceNotConnectedException"/> over the top of whatever
    /// actually failed. Nothing to restore in that case: the link is gone.
    /// </para>
    /// <para>
    /// Nor on a connection that replaced the one the operation started on (#1151): that board
    /// never had its bus switched. Each command of the restore checks again, so a replacement that
    /// arrives part-way through gets none of the rest, and that is not reported over the top of
    /// the operation's own outcome either.
    /// </para>
    /// </remarks>
    private Task RestoreLanInterfaceAsync(SdOperationConnection connection)
    {
        if (_host.IsConnected && connection.IsCurrent)
        {
            try
            {
                PrepareWifiInterfaceGuarded(connection.EnsureCurrent);
            }
            catch (DeviceNotConnectedException) when (!connection.IsCurrent)
            {
                // Replaced part-way through the restore; the rest is not sent.
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Silences streaming ahead of an SD-card operation and reports whether a live stream was
    /// actually running, so <see cref="RestoreStreamingIfNeeded"/> can put it back afterwards
    /// (#533). The stop half is unconditional even when the flag says nothing is streaming,
    /// because the flag can be stale (issue #118).
    /// </summary>
    /// <returns>
    /// <see cref="IDeviceOperationHost.IsStreaming"/> as it stood immediately before the stop.
    /// Pass it to <see cref="RestoreStreamingIfNeeded"/> from the operation's <c>finally</c>,
    /// which uses it to tell "this operation silenced a live stream" apart from "nothing was
    /// streaming to begin with".
    /// </returns>
    /// <remarks>
    /// The capture has to come before the stop with nothing in between: read it afterwards and
    /// it reports state the stop has already cleared, so the stream is never resumed. That is why
    /// the host does both as one step.
    /// </remarks>
    private bool PauseStreamingForSdOperation() => _host.SendStreamStop();

    /// <summary>
    /// Resumes streaming after an SD-card operation's defensive stop, if a live stream was
    /// actually running when the operation started (#533). Every SD operation stops streaming
    /// unconditionally before it touches the card, whether or not anyone was consuming it; left
    /// unrestored, a caller reading <see cref="DaqifiStreamingDevice.StreamSamplesAsync"/>
    /// concurrently goes silent for the rest of the read with no error, because the device is
    /// still connected — only no longer streaming.
    /// </summary>
    /// <param name="wasStreaming">
    /// Whether <see cref="IDeviceOperationHost.IsStreaming"/> was <c>true</c> immediately before
    /// this operation's defensive stop. Restoring unconditionally would start streaming on a
    /// device nothing had asked to stream from.
    /// </param>
    /// <param name="beforeStart">
    /// Called right before the start goes out; a throw from it skips the restore. A download
    /// passes its connection check, so a board that replaced the paused one is never started
    /// (owner review on #1135).
    /// </param>
    /// <remarks>
    /// Goes through <see cref="IDeviceOperationHost.StartStreaming"/> rather than a raw
    /// <c>Send(ScpiMessageProducer.StartStreaming(...))</c>, so the resumed stream gets the same
    /// per-session frame-decoder reset (timestamp anchor, gap detector) any other
    /// <see cref="DaqifiStreamingDevice.StartStreaming"/> call gets, instead of reusing the
    /// session that was running before the SD operation.
    /// </remarks>
    private void RestoreStreamingIfNeeded(bool wasStreaming, Action? beforeStart = null)
    {
        if (!wasStreaming || !_host.IsConnected)
        {
            return;
        }

        try
        {
            beforeStart?.Invoke();
            _host.StartStreaming();
        }
        catch
        {
            // Best-effort, the same as the LAN restore this mirrors (RestoreLanInterfaceAsync,
            // DownloadSdCardFileAsync's finally): called from a finally block, so letting a
            // failure here escape would replace whatever the SD operation itself threw — or
            // turn a clean success into a failure — over a device that may simply have dropped
            // between the IsConnected check above and this call. A start that could not be sent
            // leaves no session recorded, so nothing here reports a stream that never resumed.
        }
    }

    /// <summary>
    /// Splits a raw SD listing response at the <c>SYSTem:ERRor?</c> terminator reply that
    /// <see cref="GetSdCardFilesAsync"/> appends to the exchange.
    /// </summary>
    /// <param name="lines">The raw response lines captured from the device.</param>
    /// <param name="listingLines">
    /// The lines that precede the terminator — the directory listing proper — when the method
    /// returns <c>true</c>; otherwise the unmodified input.
    /// </param>
    /// <returns>
    /// <c>true</c> when the terminator was present, meaning the response is complete;
    /// <c>false</c> when it never arrived, meaning the response is missing or truncated.
    /// </returns>
    private static bool TrySplitAtSdListTerminator(
        IReadOnlyList<string> lines,
        out IReadOnlyList<string> listingLines)
    {
        // Scan from the end. A terminator reply from a PREVIOUS, timed-out exchange can still
        // be sitting in the transport buffer and lead this response; splitting at the first
        // match would then discard the listing that follows it and report an empty card —
        // exactly the failure this terminator exists to prevent.
        var terminatorIndex = -1;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            if (ScpiResponseClassifier.IsSystemErrorReplyLine(lines[i]))
            {
                terminatorIndex = i;
                break;
            }
        }

        if (terminatorIndex < 0)
        {
            listingLines = lines;
            return false;
        }

        var listing = new List<string>(terminatorIndex);
        for (var j = 0; j < terminatorIndex; j++)
        {
            // Any other terminator-shaped line is a stale reply of the same kind, not
            // directory content — no firmware listing entry can match that shape, since
            // entries are always "<path> <size>".
            if (ScpiResponseClassifier.IsSystemErrorReplyLine(lines[j]))
            {
                continue;
            }

            listing.Add(lines[j]);
        }

        listingLines = listing;
        return true;
    }

    /// <summary>
    /// What a reply to <c>SYSTem:STORage:SD:LISt?</c> turned out to be. One value per way
    /// a listing can be judged, in the order <see cref="ClassifySdListReply"/> tests them.
    /// </summary>
    private enum SdListVerdictKind
    {
        /// <summary>The <c>SYSTem:ERRor?</c> terminator never arrived: the reply is missing or cut short.</summary>
        NoTerminator = 0,

        /// <summary>The device said there is no SD card.</summary>
        NoCard,

        /// <summary>The device said the directory is not on the card.</summary>
        DirectoryNotFound,

        /// <summary>The device could not open the directory for another reason.</summary>
        FilesystemError,

        /// <summary>The reply holds a device error and no listing entries.</summary>
        DeviceError,

        /// <summary>The device's end-of-listing marker says the walk failed.</summary>
        DeviceFailed,

        /// <summary>The device's end-of-listing marker says the walk stopped early.</summary>
        DeviceIncomplete,

        /// <summary>No end-of-listing marker on firmware that sends one.</summary>
        MarkerMissing,

        /// <summary>The listing is whole.</summary>
        Complete,
    }

    /// <summary>
    /// The verdict on one SD listing reply, as given by <see cref="ClassifySdListReply"/>.
    /// </summary>
    private readonly struct SdListVerdict
    {
        internal SdListVerdict(
            SdListVerdictKind kind,
            IReadOnlyList<string> listing,
            bool hasScpiError,
            SdCardOperationException? error)
        {
            Kind = kind;
            Listing = listing;
            HasScpiError = hasScpiError;
            Error = error;
        }

        internal SdListVerdictKind Kind { get; }

        /// <summary>The reply's lines ahead of the transport terminator.</summary>
        internal IReadOnlyList<string> Listing { get; }

        /// <summary>Whether the listing holds a SCPI error line, with or without entries.</summary>
        internal bool HasScpiError { get; }

        /// <summary>
        /// The exception that reports this verdict; null only when <see cref="IsUsable"/>.
        /// </summary>
        internal SdCardOperationException? Error { get; }

        /// <summary>The listing is the card's contents and may be parsed and cached.</summary>
        internal bool IsUsable => Kind == SdListVerdictKind.Complete;

        /// <summary>
        /// The reply is of a kind that is often transient, so it is worth one more read before
        /// it is acted on: a reply that did not finish, a walk that did not reach its end, or a
        /// SCPI error (frequently the -200 of a bus that was still settling). An error can
        /// coexist with an otherwise complete listing, but cannot make a short walk usable.
        /// </summary>
        internal bool ShouldReadAgain =>
            Kind == SdListVerdictKind.NoTerminator
            || Kind == SdListVerdictKind.MarkerMissing
            || HasScpiError;
    }

    /// <summary>
    /// Examines the reply to an SD listing and gives the one verdict on it. The single place
    /// that decides whether a listing is good, used by <see cref="GetSdCardFilesAsync"/> and by
    /// the relist in <see cref="DeleteSdCardFileAsync"/> so a rule added here applies to both
    /// (#942; #887 had gone into one copy only).
    /// </summary>
    /// <param name="exchange">
    /// The raw reply, including the <c>SYSTem:ERRor?</c> terminator the exchange asked for, and
    /// whether the queue was read empty before it.
    /// </param>
    private SdListVerdict ClassifySdListReply(SdExchange exchange)
    {
        var lines = exchange.Lines;

        // Prove the EXCHANGE finished before judging what it contained. A reply cut short by
        // the completion window loses the device's marker too, so nothing else in it can be
        // trusted (#396).
        if (!TrySplitAtSdListTerminator(lines, out var listing))
        {
            return new SdListVerdict(
                SdListVerdictKind.NoTerminator,
                listing,
                hasScpiError: false,
                new SdCardListIncompleteException(lines));
        }

        var hasScpiError = ScpiResponseClassifier.ContainsScpiError(listing);

        // What the device said in words comes next, because it is the more specific answer:
        // "no card" beats "incomplete".
        var deviceError = GetSdCardListError(listing);

        // Strict-SCPI firmware (daqifi-nyquist-firmware#1274) says none of that in words: a
        // refused listing is an empty one, and the refusal is only in the queue reply that ends
        // the exchange. So a reply with no entries is judged by that reply: -241 is no card, any
        // other code a failed listing (issue #1145). Only when the queue was read empty before
        // the listing: otherwise the reply can be an entry an earlier command left. And not a
        // reply WITH entries, or whose end marker says the walk finished, because those prove the
        // walk ran. Flagged as a SCPI error so the generic case is read again, like its in-band
        // twin.
        if (deviceError == null
            && exchange.QueueWasEmpty
            && !HasListingContent(listing)
            && SdCardFileListParser.GetListingStatus(listing) != SdCardListingStatus.Complete)
        {
            var queueVerdict = ErrorQueueVerdict.Read(lines);
            if (queueVerdict.IsRefusal)
            {
                hasScpiError = true;
                deviceError = queueVerdict.ErrorCode == ScpiErrorCodeHardwareMissing
                    ? new SdCardNotPresentException(lines, queueVerdict.ErrorLine)
                    : new SdCardOperationException(
                        "The SD card list operation failed: " + queueVerdict.ErrorLine,
                        lines,
                        queueVerdict.ErrorLine);
            }
        }

        if (deviceError != null)
        {
            var kind = deviceError switch
            {
                SdCardNotPresentException => SdListVerdictKind.NoCard,
                SdCardDirectoryNotFoundException => SdListVerdictKind.DirectoryNotFound,
                SdCardFilesystemException => SdListVerdictKind.FilesystemError,
                _ => SdListVerdictKind.DeviceError,
            };
            return new SdListVerdict(kind, listing, hasScpiError, deviceError);
        }

        // The device's own end-of-listing marker (firmware #794), when it sends one. FAILED
        // means the walk could not open the directory at all; INCOMPLETE means it stopped
        // early. Either way the caller is about to cache this list and answer "is my file on
        // the card?" from it, and a device-truncated listing is the same class of wrong answer
        // as a transport-truncated one, so it raises the same exception.
        var status = SdCardFileListParser.GetListingStatus(listing);
        if (status == SdCardListingStatus.Failed || status == SdCardListingStatus.Incomplete)
        {
            return new SdListVerdict(
                status == SdCardListingStatus.Failed
                    ? SdListVerdictKind.DeviceFailed
                    : SdListVerdictKind.DeviceIncomplete,
                listing,
                hasScpiError,
                new SdCardListIncompleteException(lines));
        }

        // Specific device errors have already returned above. A timeout can leave real
        // entries followed by **ERROR and no marker (#1180). The error explains why the
        // walk stopped, but only the marker proves it finished. Older firmware never sends
        // the marker, so keep the transport terminator sufficient there (#887).
        if (status == SdCardListingStatus.Unterminated && _host.Supports(DeviceFeature.SdListingEndMarker))
        {
            return new SdListVerdict(
                SdListVerdictKind.MarkerMissing,
                listing,
                hasScpiError,
                new SdCardListIncompleteException(lines));
        }

        return new SdListVerdict(SdListVerdictKind.Complete, listing, hasScpiError, error: null);
    }

    /// <summary>
    /// Retrieves the free and total byte counts of the device's SD card.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>A task that represents the asynchronous operation, containing the SD card storage info.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="SdCardBusyException">Thrown when the device is currently logging to SD card.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    /// <exception cref="SdCardNotPresentException">Thrown when no SD card is installed in the device.</exception>
    /// <exception cref="FeatureNotSupportedException">
    /// Thrown when the device's firmware does not recognize the storage query (SCPI -113
    /// "Undefined header"), typically because it predates <see cref="DaqifiDevice.MinimumSupportedFirmware"/>;
    /// or, over a WiFi/TCP transport, when the firmware predates SD-over-WiFi support
    /// (<see cref="DeviceFeature.SdFileTransferOverWifi"/>) — the storage query drives the SD
    /// card through the same transport gate as the file operations.
    /// </exception>
    /// <exception cref="SdCardOperationException">Thrown when the device returned a SCPI error or an unparseable response.</exception>
    internal async Task<SdCardStorageInfo> GetSdCardStorageAsync(CancellationToken cancellationToken = default)
    {
        // Bound to the connection that is up now, before the connection check (#1151).
        using var connection = BindToConnection(cancellationToken);
        _host.EnsureConnected();

        await ResolveUnfinishedFormatAsync(cancellationToken).ConfigureAwait(false);

        using var fileOperation = EnterFileOperation();

        // The storage-space query drives the SD card through the same transport-aware
        // PrepareSdInterface() as LIST/GET/DELETE, so it carries the identical SD-over-WiFi
        // requirement: over WiFi it needs SdOverWifiMinFirmware (newer than v3.10.0) — else it
        // would access the SD card with the LAN still enabled on firmware that either never
        // learned to arbitrate the shared bus (< v3.7.0, #598/#599) or can wedge its TCP stack
        // doing so (not confirmed fixed up to v3.10.0, firmware#1380). Gate it up front for the same reason as its siblings.
        EnsureSdFileTransferSupportedOnTransport();

        cancellationToken.ThrowIfCancellationRequested();

        connection.EnsureCurrent();
        var wasStreaming = PauseStreamingForSdOperation();

        try
        {
            // Same prepare/finalize pairing as GetSdCardFilesAsync: the SPI bus switch and its
            // settle wait are the exchange's prepare phase and the LAN restore is its finalize
            // phase, so both halves are held by the one lock acquisition rather than only the
            // switch (#407). The settle wait also moves ahead of the exchange's stale-line
            // boundary instead of blocking a thread inside it.
            IReadOnlyList<string> lines;
            SdExchange exchange;
            var transientRetries = 0;
            var noCardRechecks = 0;
            TimeSpan? delayBeforeNextAttempt = null;

            while (true)
            {
                if (delayBeforeNextAttempt is { } delay)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    await Task.Delay(delay, Clock, connection.Token).ConfigureAwait(false);
                }

                // SYSTem:ERRor? after the query carries the device's verdict: strict-SCPI firmware
                // (daqifi-nyquist-firmware#1274) answers a refused query with nothing at all and
                // queues the error, so without it a missing card read as an unparseable reply
                // (issue #1145).
                // The queue is read empty first, so that reply is the query's own.
                exchange = await ExecuteSdExchangeAfterDrainAsync(
                    connection,
                    () =>
                    {
                        connection.Send(ScpiMessageProducer.GetSdSpace);
                        connection.Send(ScpiMessageProducer.GetSystemError);
                    },
                    completionTimeout: null).ConfigureAwait(false);
                lines = exchange.Lines;

                // "No SD Card Detected" is not trusted on first sight. The firmware answers it from
                // its last card-detect poll, which can be seconds stale, so it is asked again on the
                // schedule SD_NO_CARD_MAX_RECHECKS describes. A card that is really absent still
                // reports absent, after the last recheck (#896). This is its own schedule, not the
                // transient one below: 100 ms is too soon to outlast a poll that backs off to 5 s.
                if (ReportsNoCard(exchange))
                {
                    if (noCardRechecks++ < SD_NO_CARD_MAX_RECHECKS)
                    {
                        delayBeforeNextAttempt = SdNoCardRecheckDelay * noCardRechecks;
                        continue;
                    }

                    break;
                }

                // Any other SCPI error is retried as a transient timing failure: a volunteered
                // **ERROR line, or the query's own queued refusal when no storage figures came
                // back. Figures that parse are the device's answer whatever the queue says.
                var refused = ScpiResponseClassifier.ContainsScpiError(lines)
                    || (AttributedQueueVerdict(exchange).IsRefusal && !SdCardSpaceParser.TryParseLines(lines, out _));
                if (!refused
                    || transientRetries++ >= SD_LIST_MAX_RETRIES)
                {
                    break;
                }

                delayBeforeNextAttempt = SdInterfaceSettleDelay;
            }

            if (SdCardSpaceParser.TryParseLines(lines, out var storage))
            {
                // Figures for the card on this call's connection, not for a board that replaced it (#1151).
                connection.EnsureCurrent();
                return storage;
            }

            // Parser failed — translate the firmware response into a typed exception. The
            // volunteered **ERROR line is preferred while the firmware still prints one; the
            // queue's reply stands in for it once it does not (issue #1145).
            var queueVerdict = AttributedQueueVerdict(exchange);
            var lastScpiError = ScpiResponseClassifier.GetLastScpiErrorLine(lines) ?? queueVerdict.ErrorLine;

            if (ReportsNoCard(exchange))
            {
                throw new SdCardNotPresentException(lines, lastScpiError);
            }

            // A -113 "Undefined header" reply means the firmware doesn't recognize the storage
            // query at all — typically because it predates the version that introduced it — so
            // it gets the typed feature-gating exception instead of a generic operation error.
            // The device's answer is authoritative here, so this throws on the wire response
            // rather than on Supports(); the seam only supplies the required version and board.
            if (queueVerdict.ErrorCode == ScpiErrorCodeUndefinedHeader
                || (lastScpiError != null
                    && ScpiResponseClassifier.TryExtractErrorCode(lastScpiError, out var scpiErrorCode)
                    && scpiErrorCode == ScpiErrorCodeUndefinedHeader))
            {
                throw _host.CreateFeatureNotSupportedException(DeviceFeature.SdStorageQuery, lines);
            }

            throw new SdCardOperationException(
                lastScpiError != null
                    ? "The SD card storage query failed: " + lastScpiError
                    : "The SD card storage query returned an unparseable response.",
                lines,
                lastScpiError);
        }
        catch (OperationCanceledException ex) when (connection.IsLostConnection(ex))
        {
            throw connection.Lost(ex);
        }
        finally
        {
            // Only on the connection the stream was paused on (#1151).
            RestoreStreamingIfNeeded(wasStreaming, connection.EnsureCurrent);
        }
    }

    private static bool ContainsNoSdCardMarker(IReadOnlyList<string> lines)
    {
        return lines.Any(l => l.IndexOf("No SD Card Detected", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    /// <summary>
    /// True when the storage query's exchange says there is no card: today's
    /// <see cref="NoSdCardMarker"/> text, or, when no storage figures came back, the query's own
    /// queued <see cref="ScpiErrorCodeHardwareMissing"/>, which is all strict-SCPI firmware sends
    /// (issue #1145).
    /// </summary>
    private static bool ReportsNoCard(SdExchange exchange) =>
        ContainsNoSdCardMarker(exchange.Lines)
        || (AttributedQueueVerdict(exchange).ErrorCode == ScpiErrorCodeHardwareMissing
            && !SdCardSpaceParser.TryParseLines(exchange.Lines, out _));

    /// <summary>
    /// The verdict of the <c>SYSTem:ERRor?</c> reply that ends an SD exchange, when that reply
    /// belongs to the exchange's own commands: the queue was read empty just before it. Otherwise
    /// the reply may be an entry an earlier command left, and no verdict (no refusal) is given.
    /// </summary>
    private static ErrorQueueVerdict AttributedQueueVerdict(SdExchange exchange) =>
        exchange.QueueWasEmpty ? ErrorQueueVerdict.Read(exchange.Lines) : default;

    /// <inheritdoc />
    internal async Task<SdCardSpaceCheckResult> CheckSdCardSpaceAsync(
        SdCardCaptureEstimate? plannedCapture = null,
        long minimumFreeBytes = SdCardSpaceCheck.DefaultMinimumFreeBytes,
        CancellationToken cancellationToken = default)
    {
        // Delegates connection / logging-state validation and the typed SD exceptions
        // (no card, old firmware, unparseable response) to GetSdCardStorageAsync.
        var storage = await GetSdCardStorageAsync(cancellationToken).ConfigureAwait(false);

        var result = SdCardSpaceCheck.Evaluate(storage, plannedCapture, minimumFreeBytes);

        // Advisory only — raise the warning but never block the caller from starting logging.
        if (result.ShouldWarn)
        {
            _host.RaiseLowSdSpaceWarning(new LowSdSpaceWarningEventArgs(result));
        }

        return result;
    }


    /// <inheritdoc cref="ISdCardOperations.SetSdCardMinimumFreeSpaceAsync" />
    /// <remarks>
    /// <para>
    /// The set has no reply of its own, and firmware 3.5.0 to 3.9.1 stores any value it can parse
    /// without conditions (<c>SCPI_StorageSDMinFreeSet</c>), so the confirmation is the value read
    /// back by the <c>MINFree?</c> sent after it in the same exchange. It is a config-only write,
    /// consulted at stream start, so it is safe during a log: no bus switch, and no stop.
    /// </para>
    /// <para>
    /// A live stream is paused, because its data would bury the reply. The pause is a device-wide
    /// stop, so it must not land on a log: log starts claim the bus only while holding
    /// <see cref="_sdProtectGate"/>, so a check made under it holds until it is released.
    /// </para>
    /// </remarks>
    internal async Task SetSdCardMinimumFreeSpaceAsync(long bytes, CancellationToken cancellationToken = default)
    {
        // Argument validation precedes the connection (state) check so misuse surfaces the same
        // exception type regardless of connection state (matches SetAnalogOutput / SetDioDirection).
        if (bytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes), bytes, "Minimum free space cannot be negative.");
        }

        _host.EnsureConnected();

        await _sdProtectGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var wasStreaming = !IsBusHeldByLog() && _host.IsStreaming && PauseStreamingForSdOperation();

            try
            {
                var lines = await _host.ExecuteTextCommandAsync(
                    () =>
                    {
                        _host.Send(ScpiMessageProducer.SetSdMinimumFreeSpace(bytes));
                        _host.Send(ScpiMessageProducer.GetSdMinimumFreeSpace);
                    },
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                ThrowIfMinimumFreeSpaceNotConfirmed(lines, bytes);
            }
            finally
            {
                RestoreStreamingIfNeeded(wasStreaming);
            }
        }
        finally
        {
            _sdProtectGate.Release();
        }
    }

    /// <summary>
    /// Checks the reply to <c>SYSTem:STORage:SD:MINFree n</c> + <c>MINFree?</c>: its last bare
    /// whole number is the floor the device holds, and it has to be the one just set.
    /// </summary>
    private static void ThrowIfMinimumFreeSpaceNotConfirmed(IReadOnlyList<string> lines, long bytes)
    {
        // The value the device holds settles it, whatever else is in the reply: an error line can
        // belong to the stop that paused a live stream.
        ulong? held = null;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            if (ulong.TryParse(lines[i].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                held = value;
                break;
            }
        }

        if (held == (ulong)bytes)
        {
            return;
        }

        var lastScpiError = ScpiResponseClassifier.GetLastScpiErrorLine(lines);

        if (lastScpiError != null)
        {
            throw new SdCardOperationException(
                "The device refused the SD card minimum free space: " + lastScpiError,
                lines,
                lastScpiError);
        }

        throw new SdCardOperationException(
            held is { } reported
                ? $"The device did not take the SD card minimum free space of {bytes} bytes; it reports {reported}."
                : "The device did not answer the SD card minimum free space command, so whether the setting changed is unknown.",
            lines);
    }

    /// <inheritdoc cref="ISdCardOperations.SetSdCardCrcProtectionAsync" />
    /// <remarks>
    /// <para>
    /// No bus switch: unlike the file operations this neither mounts the card through the file
    /// system nor turns SD storage on, so it leaves the bus record (issue #941) as it found it.
    /// The firmware is what decides whether SD storage is off and idle, and says so with
    /// <c>-221</c>. Refusing locally on <see cref="SdBusMode.SdBorrowed"/> would not be safe, for
    /// the reason that record's remarks give: a borrow is not always handed back.
    /// </para>
    /// <para>
    /// The device's answer is read from its error queue (issue #1170): strict-SCPI firmware
    /// (daqifi-nyquist-firmware#1274) stops printing the <c>**ERROR</c> line, and the queue is then
    /// the only place a refusal shows up. The whole call runs under the device's exclusive
    /// operation lock. Inside it the queue is read to "No error" first, and the set goes out
    /// followed by <c>SYSTem:ERRor?</c>, so the entry that query pops is the set's own, and popping
    /// it leaves the queue clean. Its reply also proves the device got past the set, which can
    /// hold its reply for two seconds. When the read before the set did not reach "No error", a
    /// refusal in the queue reply may be an older entry and is not held against the set
    /// (<see cref="ErrorQueueVerdict.ReadAfterDrain"/>): the volunteered line, while firmware
    /// still prints one, decides then, and without one the outcome is reported as unknown.
    /// </para>
    /// <para>
    /// Calls run one at a time (<see cref="_sdProtectGate"/>), set and confirmation together, and
    /// a log start waits for the gate to make its claim. The log check is made again once the
    /// gate is held, because a log can start while this call waits behind another; from then to
    /// the end of the call no log start can claim the bus.
    /// </para>
    /// <para>
    /// Bound to the connection that is up when it is called (#1151), before it waits for the
    /// lock: once that connection is replaced, even while the call is queued behind another
    /// operation, it ends with <see cref="DeviceNotConnectedException"/> and sends the replacement
    /// board nothing (Codex review on #1167).
    /// </para>
    /// </remarks>
    internal async Task<SdCardCrcProtectionResult> SetSdCardCrcProtectionAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        using var connection = BindToConnection(cancellationToken);
        _host.EnsureConnected();
        _host.EnsureSupported(DeviceFeature.SdCardCrcProtection);

        // The device takes this only with SD storage off and idle. A log this object is running
        // has SD storage on, and turning it off to make room would end the recording, so refuse
        // without sending anything — the answer every other SD operation gives during a log.
        // A running format has SD storage on as well.
        await ResolveUnfinishedFormatAsync(cancellationToken).ConfigureAwait(false);

        using var fileOperation = EnterFileOperation();

        SdCardCrcProtectionResult result = default;
        try
        {
            await _host.RunExclusiveAsync(
                async _ => result = await SetSdCardCrcProtectionCoreAsync(enabled, connection).ConfigureAwait(false),
                connection.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (connection.IsLostConnection(ex))
        {
            throw connection.Lost(ex);
        }

        return result;
    }

    /// <summary>
    /// <see cref="SetSdCardCrcProtectionAsync"/> inside the exclusive lock, bound to
    /// <paramref name="connection"/>, whose token every wait uses.
    /// </summary>
    private async Task<SdCardCrcProtectionResult> SetSdCardCrcProtectionCoreAsync(bool enabled, SdOperationConnection connection)
    {
        await _sdProtectGate.WaitAsync(connection.Token).ConfigureAwait(false);

        try
        {
            // Again, now the gate is held: a log may have started while this call waited behind
            // another, and the defensive stop below would end it. Log starts claim the bus only
            // while holding this gate, so the answer holds until the gate is released.
            if (IsBusHeld())
            {
                throw new SdCardBusyException(Array.Empty<string>());
            }

            // Only a stream this object is running is paused, unlike the file operations' stop.
            // The stop is device-wide: on a connection made with PreserveActiveStream it would
            // end an SD log another connection is recording, which this object cannot see. With
            // that log running the device refuses the change itself (-221) and the log goes on.
            // Nothing goes to a board that replaced the one this call started on (#1151).
            connection.EnsureCurrent();
            var wasStreaming = _host.IsStreaming && PauseStreamingForSdOperation();

            try
            {
                // Read to "No error" first, so the entry the set's SYSTem:ERRor? pops is its own.
                var queueWasEmpty = await ReadErrorQueueAsync(connection.EnsureCurrent, connection.Token).ConfigureAwait(false)
                    is { ReachedEmpty: true };

                var lines = await _host.ExecuteTextCommandAsync(
                    () =>
                    {
                        connection.Send(ScpiMessageProducer.SetSdCrcProtection(enabled));
                        connection.Send(ScpiMessageProducer.GetSystemError);
                    },
                    responseTimeout: SdProtectResponseTimeout,
                    cancellationToken: connection.Token).ConfigureAwait(false);

                var result = ClassifySdCrcProtectionReply(lines, queueWasEmpty);
                if (result == SdCardCrcProtectionResult.Applied)
                {
                    result = await WaitForCardInModeAsync(connection, enabled).ConfigureAwait(false);
                }

                // The outcome describes the board the change went to: once that board was
                // replaced, even after its last reply, the card now connected was never checked,
                // so no outcome is reported for it (Codex review on #1167).
                connection.EnsureCurrent();
                return result;
            }
            finally
            {
                // Only on the connection the stream was paused on (#1151).
                RestoreStreamingIfNeeded(wasStreaming, connection.EnsureCurrent);
            }
        }
        finally
        {
            _sdProtectGate.Release();
        }
    }

    /// <summary>
    /// Waits until a card can be mounted again after the device accepted a change, and checks it
    /// came back in the requested mode, so that <see cref="SdCardCrcProtectionResult.Applied"/>
    /// means a card is ready in that mode and an SD operation started straight after
    /// <see cref="SetSdCardCrcProtectionAsync"/> finds it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The device answers the set as soon as its driver has dropped the card for
    /// re-initialization, and picks the card up again only at its next detect poll. Until then
    /// the card cannot be mounted, and the device does not wait for it: on the bench (firmware
    /// v3.9.0) an SD log started straight after a change found "No SD card detected", fell back
    /// to streaming over USB, and wrote no file, with nothing reported to Core. Measured
    /// unmountable for 0.5–1.0 s after the set returned.
    /// </para>
    /// <para>
    /// Readiness is <c>SYSTem:STORage:SD:SPACe?</c>, the only positive signal firmware v3.9.0 has:
    /// it checks the card is present and then mounts it, with SD storage left off, so the bus
    /// record (issue #941) is untouched. <c>SYSTem:STORage:SD:INFO?</c> cannot do that, since it
    /// answers from cached state whether or not a card is there. Once a mount has worked, though,
    /// its cache describes the card that just mounted, so it is read then to check the mode: the
    /// device keeps one setting, and anything else that changed it in the meantime (another
    /// connection, a raw command) leaves the card in the other mode.
    /// </para>
    /// <para>
    /// No mount within <see cref="SdProtectCardReadyTimeout"/> makes this
    /// <see cref="SdCardCrcProtectionResult.Pending"/>: the device holds the setting but no card
    /// is ready with it. That covers an empty slot, a card that refuses CRC checking (the
    /// firmware never mounts it while protection is on), and a card it cannot mount at all.
    /// </para>
    /// </remarks>
    /// <exception cref="SdCardOperationException">
    /// The card mounted in the other mode: something other than this call changed the setting.
    /// </exception>
    private async Task<SdCardCrcProtectionResult> WaitForCardInModeAsync(SdOperationConnection connection, bool enabled)
    {
        var start = Clock.GetTimestamp();

        while (true)
        {
            // Every poll is for the board the change went to: none reaches a replacement (#1151).
            // The SYSTem:ERRor? after it takes a missing card's error back off the queue: the set
            // left the queue empty, and this runs in the same exclusive section.
            var lines = await _host.ExecuteTextCommandAsync(
                () =>
                {
                    connection.Send(ScpiMessageProducer.GetSdSpace);
                    connection.Send(ScpiMessageProducer.GetSystemError);
                },
                responseTimeout: TimeSpan.FromSeconds(3),
                cancellationToken: connection.Token).ConfigureAwait(false);

            if (SdCardSpaceParser.TryParseLines(lines, out _))
            {
                var info = await _host.ExecuteTextCommandAsync(
                    () => connection.Send(ScpiMessageProducer.GetSdCardInfo),
                    cancellationToken: connection.Token).ConfigureAwait(false);

                if (TryReadCardCrcMode(info, out var cardMode))
                {
                    if (cardMode == enabled)
                    {
                        return SdCardCrcProtectionResult.Applied;
                    }

                    throw new SdCardOperationException(
                        $"The SD card came back with CRC protection {(cardMode ? "on" : "off")}, not {(enabled ? "on" : "off")} as requested: something other than this call changed the setting while Core was waiting for the card.",
                        info);
                }

                // An unreadable identity line proves nothing either way; try again in the budget.
            }

            // No delay between attempts: each exchange already waits out its own completion
            // window, which paces this at a couple of attempts a second.
            if (Clock.GetElapsedTime(start) >= SdProtectCardReadyTimeout)
            {
                return SdCardCrcProtectionResult.Pending;
            }
        }
    }

    /// <summary>
    /// Reads the card's CRC mode from a <c>SYSTem:STORage:SD:INFO?</c> reply.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The reply is read by position from the front, and its field count picks the layout:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// 8 fields, firmware v3.9.x:
    /// <c>MID,"OID","PNM",major.minor,PSN,YYYY-MM,CrcOn,Resyncs</c> (CRC flag at index 6).
    /// </description></item>
    /// <item><description>
    /// 9 fields, firmware that reports the capacity:
    /// <c>MID,"OID","PNM",major.minor,PSN,YYYY-MM,CapacityBytes,CrcOn,Resyncs</c> (CRC flag at
    /// index 7).
    /// </description></item>
    /// </list>
    /// <para>
    /// Any other count, or a field that is not the shape its position calls for (a capacity of 0
    /// or 1, which is a CRC flag one place early, included), is unreadable:
    /// a layout Core does not know is never guessed at (#1179). Reading from the end instead
    /// misread the CRC mode on a pre-release firmware that appended the capacity last. The quoted
    /// OID and PNM are the card's own text, sent raw, so they are read at their fixed widths: a
    /// comma or a quote inside them does not move the fields after them.
    /// </para>
    /// </remarks>
    /// <param name="lines">Every line the exchange returned; the last readable one wins.</param>
    /// <param name="crcOn">Whether the card was initialized with CRC checking on.</param>
    /// <returns>Whether a line of a known layout was found.</returns>
    internal static bool TryReadCardCrcMode(IReadOnlyList<string> lines, out bool crcOn)
    {
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            if (TryReadCardInfoLine(lines[i], out crcOn))
            {
                return true;
            }
        }

        crcOn = false;
        return false;
    }

    /// <summary>Reads the CRC flag from one <c>SD:INFO?</c> line of a known layout.</summary>
    private static bool TryReadCardInfoLine(string line, out bool crcOn)
    {
        crcOn = false;

        if (!TrySplitCardInfoFields(line, out var fields))
        {
            return false;
        }

        // The CRC flag and the resync count are the two fields after the date; the capacity,
        // when present, sits between the date and them.
        int crcIndex;
        switch (fields.Count)
        {
            case 8:
                crcIndex = 6;
                break;
            case 9:
                // A capacity of 0 or 1 bytes is no card's: it is a CRC flag one place early,
                // which is what an 8-field reply with one more field appended after the resync
                // count looks like. Reading it as the capacity would take the resync count for
                // the CRC flag.
                crcIndex = 7;
                if (!ulong.TryParse(fields[6], NumberStyles.None, CultureInfo.InvariantCulture, out var capacityBytes)
                    || capacityBytes <= 1)
                {
                    return false;
                }

                break;
            default:
                return false;
        }

        if (!IsUnsignedInteger(fields[0])
            || !IsUnsignedInteger(fields[crcIndex + 1]))
        {
            return false;
        }

        switch (fields[crcIndex])
        {
            case "1":
                crcOn = true;
                return true;
            case "0":
                return true;
            default:
                return false;
        }
    }

    /// <summary>The CID's OEM/application ID, as <c>SD:INFO?</c> quotes it: 2 characters.</summary>
    private const int CardOidLength = 2;

    /// <summary>The CID's product name, as <c>SD:INFO?</c> quotes it: 5 characters.</summary>
    private const int CardPnmLength = 5;

    /// <summary>
    /// Splits an <c>SD:INFO?</c> line into its fields, taking the card's OID and PNM at their
    /// fixed widths.
    /// </summary>
    /// <remarks>
    /// The firmware writes the CID's 2-character OID and 5-character PNM between quotes, raw: a
    /// quote or a comma in the card's text is sent as is, not escaped. So the two names are read
    /// by length, where any character is just data, and only the fields after them are split on
    /// commas. Each name comes back without its quotes.
    /// </remarks>
    /// <returns><see langword="false"/> when the line does not open with <c>MID,"OID","PNM",</c>.</returns>
    private static bool TrySplitCardInfoFields(string line, out List<string> fields)
    {
        fields = new List<string>();
        line = line.Trim();

        var midEnd = line.IndexOf(',', StringComparison.Ordinal);
        if (midEnd < 0)
        {
            return false;
        }

        // ,"OO","PPPPP", after the MID: each name's quotes, then the comma after it.
        var oidQuote = midEnd + 1;
        var pnmQuote = oidQuote + CardOidLength + 3;
        var tailStart = pnmQuote + CardPnmLength + 3;
        if (line.Length < tailStart
            || line[oidQuote] != '"'
            || line[oidQuote + CardOidLength + 1] != '"'
            || line[oidQuote + CardOidLength + 2] != ','
            || line[pnmQuote] != '"'
            || line[pnmQuote + CardPnmLength + 1] != '"'
            || line[pnmQuote + CardPnmLength + 2] != ',')
        {
            return false;
        }

        fields.Add(line[..midEnd].Trim());
        fields.Add(line.Substring(oidQuote + 1, CardOidLength));
        fields.Add(line.Substring(pnmQuote + 1, CardPnmLength));
        foreach (var field in line[tailStart..].Split(','))
        {
            fields.Add(field.Trim());
        }

        return true;
    }

    private static bool IsUnsignedInteger(string field) =>
        ulong.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    /// <summary>
    /// Turns the reply to <c>SYSTem:STORage:SD:PROTect n</c> + <c>SYSTem:ERRor?</c> into the
    /// documented outcome of <see cref="SetSdCardCrcProtectionAsync"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The codes are the ones <c>SCPI_StorageSDProtectSet</c> pushes at firmware v3.9.0:
    /// <c>-221</c> when SD storage is on or busy (the value is not stored), and <c>-200</c> when
    /// the value is stored but the driver has not applied it within the firmware's two-second
    /// wait, because the SD task is not running. <c>-113</c> is firmware that does not know the
    /// command at all, which the version gate should already have kept from being sent.
    /// </para>
    /// <para>
    /// The verdict is the queue reply's (issue #1170), the same on firmware that volunteers an
    /// <c>**ERROR</c> line and on strict-SCPI firmware that does not. A queued refusal that cannot
    /// be pinned on the set, because the read before it stopped early, may be an older command's
    /// or the set's own. With no volunteered refusal beside it to decide, the outcome is unknown
    /// and reported as such: the card-mode check cannot settle it, because a card already in the
    /// requested mode reads the same whether the set was accepted or refused (Codex review on
    /// #1173).
    /// </para>
    /// </remarks>
    /// <param name="lines">Every line the exchange returned.</param>
    /// <param name="queueWasEmpty">Whether the queue was read to "No error" just before the set.</param>
    private SdCardCrcProtectionResult ClassifySdCrcProtectionReply(IReadOnlyList<string> lines, bool queueWasEmpty)
    {
        var verdict = ErrorQueueVerdict.ReadAfterDrain(lines, queueWasEmpty);

        if (!verdict.Answered)
        {
            if (lines.Any(ScpiResponseClassifier.IsSystemErrorReplyLine))
            {
                throw new SdCardOperationException(
                    "The device reported an error after the SD CRC protection command that may be left over from an earlier command, so whether the setting changed is unknown.",
                    lines);
            }

            throw new SdCardOperationException(
                "The device did not answer the SD CRC protection command, so whether the setting changed is unknown.",
                lines);
        }

        if (verdict.ErrorLine is not { } refusal)
        {
            return SdCardCrcProtectionResult.Applied;
        }

        switch (verdict.ErrorCode)
        {
            case ScpiErrorCodeExecutionError:
                return SdCardCrcProtectionResult.Pending;
            case ScpiErrorCodeSettingsConflict:
                throw new SdCardBusyException(lines, refusal);
            case ScpiErrorCodeUndefinedHeader:
                throw _host.CreateFeatureNotSupportedException(DeviceFeature.SdCardCrcProtection, lines);
        }

        throw new SdCardOperationException(
            "The device refused the SD CRC protection command: " + refusal,
            lines,
            refusal);
    }

    /// <inheritdoc cref="ISdCardOperations.GetSdCardCrcProtectionAsync" />
    /// <remarks>
    /// A plain query: no bus switch and no stream pause, so it is safe during an SD log, where a
    /// pause would end the recording.
    /// </remarks>
    internal async Task<bool> GetSdCardCrcProtectionAsync(CancellationToken cancellationToken = default)
    {
        _host.EnsureConnected();
        _host.EnsureSupported(DeviceFeature.SdCardCrcProtection);

        cancellationToken.ThrowIfCancellationRequested();

        var lines = await _host.ExecuteTextCommandAsync(
            () => _host.Send(ScpiMessageProducer.GetSdCrcProtection),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        // The last readable answer, the line closest to the query.
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            switch (lines[i].Trim())
            {
                case "1":
                    return true;
                case "0":
                    return false;
            }
        }

        var lastScpiError = ScpiResponseClassifier.GetLastScpiErrorLine(lines);

        if (lastScpiError != null
            && ScpiResponseClassifier.TryExtractErrorCode(lastScpiError, out var code)
            && code == ScpiErrorCodeUndefinedHeader)
        {
            throw _host.CreateFeatureNotSupportedException(DeviceFeature.SdCardCrcProtection, lines);
        }

        throw new SdCardOperationException(
            lastScpiError != null
                ? "The SD CRC protection query failed: " + lastScpiError
                : "The SD CRC protection query returned no readable answer.",
            lines,
            lastScpiError);
    }

    /// <summary>
    /// Starts logging data to the SD card and returns the effective session details.
    /// </summary>
    /// <param name="fileName">
    /// The name of the log file. If null or empty, a timestamped name is generated automatically
    /// using the pattern "log_YYYYMMDD_HHMMSS" with an extension matching <paramref name="format"/>
    /// (.bin for Protobuf, .json for JSON, .csv for CSV).
    /// </param>
    /// <param name="format">The logging format to use. Defaults to <see cref="SdCardLogFormat.Protobuf"/>.</param>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>
    /// A task that resolves to an <see cref="SdCardRecording"/> carrying the effective on-card
    /// file name (supplied or auto-generated), the logging format, and the channels recorded.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The device answers none of the commands that start a log, so whether it refused is read
    /// from its error queue: emptied before the first command (after stopping a live stream), read
    /// again once the start has gone out (issue #1086). Any entry there, or a queue that cannot be
    /// read to "No error", fails the start through the same cleanup as a failed send.
    /// </para>
    /// <para>
    /// The digital port enable is set from Core's record of the digital channels before the start
    /// (issue #1100), since the device otherwise keeps whatever an earlier session left.
    /// </para>
    /// </remarks>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="SdCardRequiresUsbException">Thrown when the device is not connected over USB/serial.</exception>
    /// <exception cref="SdCardBusyException">Thrown when an SD log is already starting, recording or stopping.</exception>
    /// <exception cref="SdCardLogStartRefusedException">Thrown when the device queued an error for the start.</exception>
    /// <exception cref="DeviceCommandFailedException">Thrown when the start could not be confirmed from the error queue.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    internal async Task<SdCardRecording> StartSdCardLoggingAsync(string? fileName = null, SdCardLogFormat format = SdCardLogFormat.Protobuf, CancellationToken cancellationToken = default)
    {
        _host.EnsureConnected();

        if (!_host.IsUsbConnection)
        {
            throw new SdCardRequiresUsbException(
                "SD card logging requires a USB/serial connection. Starting a logging session " +
                "disables the LAN interface to give the SD card the shared SPI bus, which over " +
                "a network connection would drop the very link the command arrived on. " +
                "Listing, downloading and deleting SD files work over WiFi only on firmware " +
                "newer than v3.10.0.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        var extension = format switch
        {
            SdCardLogFormat.Json => ".json",
            SdCardLogFormat.Csv => ".csv",
            _ => ".bin",
        };

        var logFileName = !string.IsNullOrWhiteSpace(fileName)
            ? fileName!
            // Local wall clock, read through the device's clock (issue #637): the name a
            // user sees on the card should match the clock on the wall where the device is,
            // and reading it through the provider is what makes the generated name
            // deterministic in a test instead of whatever second the run landed on.
            : $"log_{Clock.GetLocalNow().DateTime:yyyyMMdd_HHmmss}{extension}";

        // Before the first send: a bad name must not leave LAN switched off behind it.
        ScpiMessageProducer.ValidateSdFileName(logFileName);

        // SdCardLogFormat integer values map 1:1 to the SYSTem:STReam:FORmat SCPI argument
        var formatCommand = ScpiMessageProducer.SetStreamFormat((int)format);

        // Under the CRC protection gate: a change that is running has already checked for a log
        // and is about to send, or has sent, its defensive stream stop, which would end this one.
        // Waiting here lets it finish and confirm the card first.
        await ResolveUnfinishedFormatAsync(cancellationToken).ConfigureAwait(false);
        await _sdProtectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool wasLiveStreaming;
        try
        {
            // Read before the claim: a start that is cancelled or fails runs the stop sequence,
            // which stops a live stream that was running before it and has nothing to do with it.
            wasLiveStreaming = _host.IsStreaming && !_host.IsLoggingToSdCard;

            // Recorded before the first command, so the other SD operations — and a second start —
            // refuse from here on rather than only once the last command has gone (issue #941).
            ClaimBusForLogStart();
        }
        finally
        {
            _sdProtectGate.Release();
        }

        SdCardRecording recording;
        try
        {
            // A live stream is stopped first, so the queue can be read: a text exchange during
            // it would misframe its frames. The SD start would stop it anyway, and a start that
            // fails resumes it (RestoreStreamingIfNeeded below).
            if (wasLiveStreaming)
            {
                _host.SendStreamStop();
            }

            // Empty the error queue, so what it holds after the start came from the start and not
            // from an earlier command (issue #1086). Asked again when a reply goes missing; if no
            // read reaches "No error", nothing is sent, since an earlier error left there would
            // be read after the start and taken for its refusal.
            await EmptyErrorQueueBeforeLogStartAsync(cancellationToken).ConfigureAwait(false);

            // SD card and LAN share the SPI bus on the hardware, so LAN must be
            // disabled before the SD card can be used.
            _host.Send(ScpiMessageProducer.DisableNetworkLan);
            await Task.Delay(SdLogStartCommandSpacing, Clock, cancellationToken).ConfigureAwait(false);

            _host.Send(ScpiMessageProducer.EnableStorageSd);
            await Task.Delay(SdLogStartCommandSpacing, Clock, cancellationToken).ConfigureAwait(false);

            // Route the data stream to the SD card interface.
            _host.Send(ScpiMessageProducer.SetStreamInterface(StreamInterface.SdCard));
            await Task.Delay(SdLogStartCommandSpacing, Clock, cancellationToken).ConfigureAwait(false);

            _host.Send(ScpiMessageProducer.SetSdLoggingFileName(logFileName));
            await Task.Delay(SdLogStartCommandSpacing, Clock, cancellationToken).ConfigureAwait(false);

            _host.Send(formatCommand);
            await Task.Delay(SdLogStartCommandSpacing, Clock, cancellationToken).ConfigureAwait(false);

            // The channels the log records, as Core holds them. The device records its digital
            // port when the port enable is on, and keeps that enable from whatever session set it
            // last, so it is set here from Core's own record (issue #1100). Not when the device
            // has described no digital channel: there is nothing to set it from.
            var (_, digitalChannels, hasDigitalChannels) = RecordedChannels();
            if (hasDigitalChannels)
            {
                _host.Send(digitalChannels.Length > 0
                    ? ScpiMessageProducer.EnableDioPorts
                    : ScpiMessageProducer.DisableDioPorts);
                await Task.Delay(SdLogStartCommandSpacing, Clock, cancellationToken).ConfigureAwait(false);
            }

            // Checked here, once the stream is routed to the card in its format and channel set:
            // that is the configuration the device checks the rate against. A rate inherited
            // from a faster USB stream would otherwise be refused, and nothing recorded.
            await _host.LowerInheritedStreamingFrequencyAsync(cancellationToken).ConfigureAwait(false);

            var startCommand = ScpiMessageProducer.StartStreaming(_host.SampleRateHz).Data;
            await ConfirmLogSetupAsync(logFileName, startCommand, cancellationToken).ConfigureAwait(false);
            _host.StartSdCardLogStream(_host.SampleRateHz);

            // Read once the start is recorded: from here a channel change is refused, so this is
            // the set the device started with, including any change that went out before the start
            // (issue #1100).
            var (analogChannels, recordedDigital, _) = RecordedChannels();
            recording = new SdCardRecording(logFileName, format)
            {
                AnalogChannelNumbers = analogChannels,
                DigitalChannelNumbers = recordedDigital,
            };

            await ConfirmLogStartAsync(logFileName, startCommand, cancellationToken).ConfigureAwait(false);

            // From the mode this start claimed. Nothing else leaves LogStarting — a stop is refused
            // on it and the cleanup below is this start's own — so this cannot miss.
            MoveBusMode(SdBusMode.LogStarting, SdBusMode.Logging);
        }
        catch
        {
            // A cancellation or a failed send part-way through leaves the device wherever the
            // commands already sent put it: LAN off, SD storage on, and possibly the stream
            // routed to the card in a text format — with nothing recording, and nothing in
            // Core saying so. The stop sequence sets each of those back to its default, so it
            // is the right cleanup after any step (issue #941). Best-effort: if the link is
            // what failed, the stop cannot go out either, and the exception that reaches the
            // caller must be the start's own.
            try
            {
                TryEndLoggingSessionFrom(SdBusMode.LogStarting);
            }
            catch
            {
                // The start's exception is the one to report.
            }

            // The cleanup's StopStreamData also silenced a live stream that was running before
            // this start. Its consumer would otherwise go quiet with no error, the failure #533
            // fixed for the other SD operations, so it is resumed the same way.
            RestoreStreamingIfNeeded(wasLiveStreaming);

            throw;
        }

        return recording;
    }

    /// <summary>
    /// Reads the error queue to "No error" before an SD log start sends anything, and throws,
    /// with nothing sent, when no read gets there (issue #1086).
    /// </summary>
    /// <remarks>
    /// The read after the start blames anything it finds on the start, so an earlier error must be
    /// off the queue first. A read that gets no reply, or stops before "No error", is asked again.
    /// An entry the reads find is an earlier command's and is dropped.
    /// </remarks>
    /// <exception cref="DeviceCommandFailedException">The queue could not be read to "No error"; the start was not sent.</exception>
    private async Task EmptyErrorQueueBeforeLogStartAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < SdLogStartQueueReadAttempts; attempt++)
        {
            if (await ReadErrorQueueAsync(cancellationToken).ConfigureAwait(false) is { ReachedEmpty: true })
            {
                return;
            }
        }

        throw DeviceCommandFailedException.NotSent(
            ScpiMessageProducer.StartStreaming(_host.SampleRateHz).Data,
            new TimeoutException(
                "The device's error queue could not be read to \"No error\" before the SD log start, " +
                "so a refusal of the start could not be told from an error an earlier command left " +
                "there. Check the connection and retry."));
    }

    /// <summary>
    /// Reads the error queue before an SD log start is sent and throws, with no start sent, unless
    /// the device took every command that sets the log up.
    /// </summary>
    /// <remarks>
    /// A device that refuses the file name keeps the name of the last log, and the start then
    /// empties that file on firmware before 3.10.0. Seen on 3.9.1, which had reported "No SD card
    /// detected". As after the start, only the first read can confirm.
    /// </remarks>
    /// <exception cref="SdCardLogStartRefusedException">The device queued an error.</exception>
    /// <exception cref="DeviceCommandFailedException">The first read did not reach "No error", and a second read found no error.</exception>
    private async Task ConfirmLogSetupAsync(string logFileName, string startCommand, CancellationToken cancellationToken)
    {
        if (!await ReadsNoRefusalAsync(logFileName, null, cancellationToken).ConfigureAwait(false))
        {
            throw DeviceCommandFailedException.NotSent(
                startCommand,
                new TimeoutException(
                    "The device did not confirm the file name and the settings of the SD log, so the log " +
                    "was not started: it could have been written over the last one. Check the connection and retry."));
        }
    }

    /// <summary>
    /// Reads the error queue after an SD log start and throws unless it confirms the start: its
    /// first read reached "No error" with nothing queued (issue #1086).
    /// </summary>
    /// <remarks>
    /// <para>
    /// None of the start's commands is answered, so a refusal shows only in the queue. The device
    /// holds the reply until it has finished the start, which waits for the card, hence the long
    /// wait for each first reply.
    /// </para>
    /// <para>
    /// Only the first read can confirm the start. When its reply goes missing or stops short, the
    /// device may already have handed that read the refusal and taken it off the queue, so an empty
    /// queue on a second read proves nothing. The second read is still made, to report a refusal it
    /// does find; otherwise the start is reported unconfirmed and not as a recording.
    /// </para>
    /// </remarks>
    /// <exception cref="SdCardLogStartRefusedException">The device queued an error.</exception>
    /// <exception cref="DeviceCommandFailedException">The first read did not reach "No error", and a second read found no error.</exception>
    private async Task ConfirmLogStartAsync(string logFileName, string startCommand, CancellationToken cancellationToken)
    {
        if (!await ReadsNoRefusalAsync(logFileName, SdLogStartErrorReplyTimeout, cancellationToken).ConfigureAwait(false))
        {
            throw DeviceCommandFailedException.Unconfirmed(startCommand, null);
        }
    }

    /// <summary>
    /// Reads the error queue, and once more when the first read does not reach "No error".
    /// </summary>
    /// <returns>Whether the first read reached "No error" with nothing queued.</returns>
    /// <exception cref="SdCardLogStartRefusedException">A read found an error.</exception>
    private async Task<bool> ReadsNoRefusalAsync(string logFileName, TimeSpan? firstReplyTimeout, CancellationToken cancellationToken)
    {
        if (await ReadErrorQueueAsync(firstReplyTimeout, cancellationToken).ConfigureAwait(false) is { } first)
        {
            if (first.Entries.Count > 0)
            {
                throw new SdCardLogStartRefusedException(logFileName, first.Entries);
            }

            if (first.ReachedEmpty)
            {
                return true;
            }
        }

        if (await ReadErrorQueueAsync(firstReplyTimeout, cancellationToken).ConfigureAwait(false)
            is { Entries.Count: > 0 } retry)
        {
            throw new SdCardLogStartRefusedException(logFileName, retry.Entries);
        }

        return false;
    }

    /// <summary>
    /// The enabled analog and digital channel numbers, each ascending, as Core records them, and
    /// whether the device has described any digital channel at all.
    /// </summary>
    private (int[] Analog, int[] Digital, bool HasDigital) RecordedChannels()
    {
        var channels = _host.SnapshotChannels();

        int[] Enabled(ChannelType type) => channels
            .Where(channel => channel.Type == type && channel.IsEnabled)
            .Select(channel => channel.ChannelNumber)
            .Distinct()
            .Order()
            .ToArray();

        return (
            Enabled(ChannelType.Analog),
            Enabled(ChannelType.Digital),
            channels.Any(channel => channel.Type == ChannelType.Digital));
    }

    /// <summary>
    /// Stops logging data to the SD card.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="SdCardBusyException">Thrown when an SD log start, or another stop, is still going out.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    internal Task StopSdCardLoggingAsync(CancellationToken cancellationToken = default)
    {
        _host.EnsureConnected(cancellationToken);

        EndLoggingSession();

        return Task.CompletedTask;
    }

    /// <summary>
    /// Sends everything that ends a logging session and puts the device back as live streaming
    /// and the other SD operations expect it. The one path for
    /// <see cref="StopSdCardLoggingAsync"/> and for
    /// <see cref="DaqifiStreamingDevice.StopStreaming"/> during a log, so the two cannot drift
    /// (issue #932).
    /// </summary>
    /// <remarks>
    /// The session ends as soon as the stop has gone out, not after the last command: the firmware
    /// closes the log on the stop itself, so from there the card is free. If a later command
    /// fails, the connection has failed with it. <see cref="StopSdCardLoggingAsync"/> sends the
    /// whole sequence again however often it is called, and the next initialization repairs the
    /// format and the routing. A stop that fails leaves the session as it was.
    /// <para>
    /// A stop is refused while a start sequence is going out. The start has not yet set
    /// <see cref="ISdCardOperationHost.IsLoggingToSdCard"/>, so the stop used to hand the bus back
    /// as <see cref="SdBusMode.LanActive"/> and re-admit the file operations under a start that
    /// kept sending commands. A start that fails cleans up through
    /// <see cref="TryEndLoggingSessionFrom"/> directly.
    /// </para>
    /// </remarks>
    /// <exception cref="SdCardBusyException">An SD log start, or another stop, is still going out.</exception>
    internal void EndLoggingSession()
    {
        while (true)
        {
            // LogEnding too: a second stop that ran alongside the first released the bus when it
            // finished, admitting a new start while the first was still sending the commands
            // that disable storage and route the stream back to USB.
            // And a format: its stop sequence would switch SD storage off under the format and
            // take over the format's claim on the bus. No log can be running then.
            var current = BusMode;
            if (current is SdBusMode.LogStarting or SdBusMode.LogEnding
                or SdBusMode.Formatting or SdBusMode.FormatUnfinished)
            {
                throw new SdCardBusyException(Array.Empty<string>());
            }

            // Re-read and retry if the mode moved since: a start or a stop that claimed the bus
            // in between must be refused, not overwritten.
            if (TryEndLoggingSessionFrom(current))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Moves the bus from <paramref name="from"/> to <see cref="SdBusMode.LogEnding"/> and sends
    /// the stop sequence, or returns <c>false</c> without sending anything when the bus was no
    /// longer in <paramref name="from"/>. Called directly, from
    /// <see cref="SdBusMode.LogStarting"/>, only by the failure cleanup of
    /// <see cref="StartSdCardLoggingAsync"/>, which owns that mode.
    /// </summary>
    private bool TryEndLoggingSessionFrom(SdBusMode from)
    {
        // Never LogEnding -> LogEnding: the claim must be exclusive, or two stops each run the
        // sequence and the first to finish releases the bus under the other.
        if (from == SdBusMode.LogEnding || !MoveBusMode(from, SdBusMode.LogEnding))
        {
            return false;
        }

        try
        {
            SendLogStopSequence();
        }
        finally
        {
            // A stop that could not be sent leaves the session, and so the bus, with the log.
            // This stop owns LogEnding, so nothing else has moved it.
            MoveBusMode(
                SdBusMode.LogEnding,
                _host.IsLoggingToSdCard ? SdBusMode.Logging : SdBusMode.LanActive);
        }

        return true;
    }

    private void SendLogStopSequence()
    {
        // Defensive: always send stop command even if IsStreaming is stale (see issue #118)
        _host.SendStreamStop();

        // Put the stream encoding back to protobuf, the format the library runs live streaming in
        // (DaqifiDevice.InitializeAsync sets it at connect time, and the frame decoder reads
        // nothing else). StartSdCardLoggingAsync sets SYSTem:STReam:FORmat to the session's
        // log format, and the firmware holds ONE encoding for every interface
        // (SCPIInterface.c, streaming.c), so a JSON or CSV session left live streaming emitting
        // text that the protobuf framing silently dropped until the next reconnect (closes #851).
        //
        // Protobuf rather than "whatever the format was before the session": the library keeps no
        // record of the device's previous encoding, and it cannot read one back here — the query
        // needs a text exchange, which the firmware refuses while the SD manager is still busy.
        // Protobuf is not a guess, though: it is the format the library itself establishes on
        // every connection, so for any session this library started it IS the format the session
        // started from. A caller that chose a different live format by hand must set it again.
        //
        // Sent right after the stop and ahead of the bus teardown: it mirrors the position the
        // start sends it from, and it is the one command here that applies on every transport,
        // so it stays out of the USB-only block below.
        _host.Send(ScpiMessageProducer.SetProtobufStreamFormat);

        _host.Send(ScpiMessageProducer.DisableStorageSd);

        // Restore stream interface to USB so subsequent non-SD operations work.
        if (_host.IsUsbConnection)
        {
            _host.Send(ScpiMessageProducer.SetStreamInterface(StreamInterface.Usb));

            // Re-enable LAN interface. StartSdCardLoggingAsync disables LAN because
            // the SD card and WiFi/LAN share the SPI bus on the hardware.
            //
            // Only over USB, and for the same reason PrepareWifiInterface() is transport-aware:
            // over WiFi/TCP the LAN was never disabled (nothing can disable it from the other
            // end of the connection it carries), and LAN:ENAbled 1 re-initializes the WiFi
            // module — which would drop the very link this command arrived on. A session that
            // logged over USB, disconnected, and came back over WiFi could otherwise call this
            // and cut itself off (#327).
            _host.Send(ScpiMessageProducer.EnableNetworkLan);
        }
    }

    /// <summary>
    /// Deletes a file from the SD card.
    /// </summary>
    /// <param name="fileName">
    /// The file to delete: its <see cref="SdCardFileInfo.RelativePath"/>, or a bare file name that
    /// <see cref="ResolveListedFileName"/> resolves against the last listing.
    /// </param>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="SdCardBusyException">Thrown when the device is currently logging to SD card.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when the filename is null, empty, or contains invalid characters, or is a bare name
    /// that more than one bucket folder in the last listing holds; nothing is sent then.
    /// </exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    /// <exception cref="SdCardNotPresentException">Thrown when the device reports no SD card.</exception>
    /// <exception cref="SdCardListIncompleteException">
    /// Thrown when the listing that follows the delete cannot be trusted as complete, by the
    /// same rules <see cref="GetSdCardFilesAsync"/> applies. <see cref="SdCardFiles"/> keeps the
    /// value it had before the call.
    /// </exception>
    internal async Task DeleteSdCardFileAsync(string fileName, CancellationToken cancellationToken = default)
    {
        // Bound to the connection that is up now, before the connection check: a board that
        // replaces this one mid-call is never sent the DELete (#1151).
        using var connection = BindToConnection(cancellationToken);
        _host.EnsureConnected();

        // Ahead of anything that can send a command, the unfinished-format check included: a name
        // that is refused (invalid, or ambiguous across bucket folders) must send nothing at all.
        ScpiMessageProducer.ValidateSdFileName(fileName);

        // The path the DELete names, and the one the relist below is checked for (issue #1174).
        fileName = ResolveListedFileName(fileName, connection.Generation);

        await ResolveUnfinishedFormatAsync(cancellationToken).ConfigureAwait(false);

        using var fileOperation = EnterFileOperation();

        EnsureSdFileTransferSupportedOnTransport();

        cancellationToken.ThrowIfCancellationRequested();

        connection.EnsureCurrent();
        var wasStreaming = PauseStreamingForSdOperation();

        try
        {
            // Same prepare/finalize treatment as GetSdCardFilesAsync, for the same reasons — the
            // SPI switch stays serialized against competing text exchanges, its settle wait stays
            // outside the stale-line boundary, and the restore stays under the same lock as the
            // switch instead of running from a finally after the lock has been dropped. The
            // consequence of a stale line is milder here (delete keys off ContainsScpiError, so it
            // would mean a pointless delete-and-relist retry rather than a bad listing) but it is
            // the same defect.
            //
            // The error queue is read empty first (issue #1145), so the terminator's reply is the
            // DELETE's own error, ahead of the listing's (FIFO), and not one an earlier command left.
            var exchange = await ExecuteSdExchangeAfterDrainAsync(
                connection,
                () =>
                {
                    connection.Send(ScpiMessageProducer.DeleteSdFile(fileName));
                    connection.Send(ScpiMessageProducer.GetSdFileList);

                    // Transport terminator, exactly as the read path sends it.
                    // Without it a reply cut short by the completion window is
                    // indistinguishable from a complete one that carried no
                    // device marker -- and the second of those is legitimate
                    // (pre-#796 firmware), so the status alone cannot tell them
                    // apart. This is what makes "the exchange finished" a fact
                    // rather than an assumption.
                    connection.Send(ScpiMessageProducer.GetSystemError);
                },
                // Same completion window the read path uses for the same
                // command. Without it this exchange takes the 250 ms default,
                // and the firmware walks the directory tree between chunks --
                // so a merely-slow listing is cut off BEFORE its terminator
                // arrives. That reply is refused (NoTerminator), never cached,
                // so too short a window would make a delete report an
                // incomplete listing for a card that answered correctly.
                SdListCompletionTimeout).ConfigureAwait(false);

            if (GetDeleteExchangeError(exchange) != null)
            {
                for (var retry = 0; retry < SD_LIST_MAX_RETRIES; retry++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    await Task.Delay(SdInterfaceSettleDelay, Clock, connection.Token).ConfigureAwait(false);

                    exchange = await ExecuteSdExchangeAfterDrainAsync(
                        connection,
                        () =>
                        {
                            connection.Send(ScpiMessageProducer.DeleteSdFile(fileName));
                            connection.Send(ScpiMessageProducer.GetSdFileList);
                            connection.Send(ScpiMessageProducer.GetSystemError);
                        },
                        // The retry needs the window as much as the first
                        // attempt: it is the same listing, and a retry that
                        // truncates hands the same partial list to the same
                        // cache.
                        SdListCompletionTimeout).ConfigureAwait(false);

                    if (GetDeleteExchangeError(exchange) == null)
                    {
                        break;
                    }
                }
            }

            // The error from an exchange that actually SENT the delete, taken
            // before the relist retry below can reassign `exchange`. Without this
            // capture the check further down reads whichever reply came last,
            // and a transient error from a LIST-only retry -- a bus still
            // settling, the -200 this file documents elsewhere -- was reported
            // as "the delete operation failed" for a delete that had already
            // succeeded and was never re-sent.
            var deleteExchangeError = GetDeleteExchangeError(exchange);
            var deleteExchangeLines = exchange.Lines;

            // The verdict on the listing that came back with the delete, from the
            // same method the read path uses (#942).
            var verdict = ClassifySdListReply(exchange);

            // No card is the answer, whichever way the device said it: today's
            // text, or the queue's -241 (issue #1145). Ahead of the delete's own
            // error, which is the same refusal and says less.
            if (verdict.Kind == SdListVerdictKind.NoCard)
            {
                throw verdict.Error!;
            }

            if (deleteExchangeError == null)
            {
                // A reply that did not finish, or a walk that did not reach its
                // end, with no error to explain it, is a one-off stall, and the
                // read path gives that a second attempt for the same reason.
                // Re-LIST only: the DELETE was accepted -- nothing reported
                // otherwise -- so re-sending it would ask the device to remove a
                // file that is already gone and turn a transient stall into a
                // hard error. That is also why this is a separate loop from the
                // error retry above, which re-sends both deliberately because
                // there the delete itself may not have landed.
                for (var retry = 0; retry < SD_LIST_MAX_RETRIES && verdict.ShouldReadAgain; retry++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    await Task.Delay(SdInterfaceSettleDelay, Clock, connection.Token).ConfigureAwait(false);

                    exchange = await ExecuteSdExchangeAfterDrainAsync(
                        connection,
                        () =>
                        {
                            connection.Send(ScpiMessageProducer.GetSdFileList);
                            connection.Send(ScpiMessageProducer.GetSystemError);
                        },
                        SdListCompletionTimeout).ConfigureAwait(false);

                    verdict = ClassifySdListReply(exchange);
                }
            }

            // The DELETE's own outcome, judged before anything about the
            // listing. The retry loop above exits either way, so a delete the
            // device refused on BOTH attempts arrives here with its error line
            // intact. An otherwise complete listing can include the other files
            // and a SCPI error from the delete. Check the target itself before
            // reporting success or a failed list.
            var listedFiles = SdCardFileListParser.ParseFileList(verdict.Listing);
            var stillListed = listedFiles.Any(
                f => string.Equals(f.RelativePath, fileName, StringComparison.OrdinalIgnoreCase));
            var goneFromCard = verdict.Kind != SdListVerdictKind.NoTerminator
                && SdCardFileListParser.GetListingStatus(verdict.Listing)
                    == SdCardListingStatus.Complete
                && !stillListed;

            // A refused bare name can be a caller passing FileName for a bucket file that the
            // listing it was resolved against did not hold yet (or there was no listing).
            // Absence at the root does not prove that file was deleted. Report its
            // actual path(s), but never retry a destructive operation on a different path.
            var queueVerdict = ErrorQueueVerdict.Read(deleteExchangeLines);
            if (goneFromCard && !fileName.Contains('/') && (deleteExchangeError != null || queueVerdict.IsRefusal))
            {
                var paths = listedFiles
                    .Where(f => string.Equals(f.FileName, fileName, StringComparison.OrdinalIgnoreCase))
                    .Select(f => f.RelativePath)
                    .ToArray();
                if (paths.Length > 0)
                {
                    var error = deleteExchangeError ?? queueVerdict.ErrorLine;
                    throw new SdCardOperationException(
                        $"The SD card delete operation failed: {error}. "
                        + $"Use the listed relative path of the file you intend to delete: {string.Join(", ", paths)}.",
                        exchange.Lines,
                        error);
                }
            }

            if (deleteExchangeError != null)
            {
                // ...unless the card itself says the file is gone. An error
                // line carries no origin: the exchange sends DELETE, LIST and
                // SYSTem:ERRor? together, and the LIST has failure modes of
                // its own (busy, the 10 s large-directory timeout) that have
                // nothing to do with the delete. The retry then re-sends the
                // DELETE for a file the first attempt already removed, the
                // device answers "delete operation failed" because it is not
                // there, and that second, genuine error would be reported as
                // the delete failing.
                //
                // The listing in the same exchange settles it. If it rendered
                // completely and the file is absent, the delete happened --
                // whatever the error line was about. Verifying the outcome
                // beats attributing the error, which the wire format does not
                // let us do.
                // Absence only proves anything if the listing is WHOLE. A
                // terminated reply says the exchange finished, not that the
                // device's walk reached the end of the tree, and a listing
                // can be missing the target because it stopped early --
                // reading that as "deleted" is the same wrong answer pointed
                // the other way. Only the device's own Complete marker rules
                // it out, so against firmware that sends no marker the error
                // stands, exactly as it did before this check existed.
                //
                // Asked of the terminator and the marker, not of the verdict:
                // the last file on the card leaves a listing that is nothing
                // but the error line and "__END_OF_LIST__ OK", which the
                // verdict calls a DeviceError. The walk still finished and
                // the file is still absent, so the delete is not to blame --
                // the listing's own error is what is reported, below.
                if (!goneFromCard)
                {
                    throw new SdCardOperationException(
                        "The SD card delete operation failed: " + deleteExchangeError,
                        exchange.Lines,
                        deleteExchangeError);
                }
            }
            else if (queueVerdict.IsRefusal && !goneFromCard)
            {
                // A refusal that could not be attributed: the queue read ahead of the exchange got
                // no usable reply, so the terminator's error may be an earlier command's and is not
                // counted as the delete's (issue #1145). That leaves the delete unconfirmed, and
                // only the same positive proof of absence the attributed branch demands settles it.
                // The file still listed means the delete did not happen. The file missing from a
                // walk the device did not mark Complete (pre-marker firmware, or a walk cut short)
                // proves nothing either way, so the delete stays unconfirmed and the cache is kept.
                throw new SdCardOperationException(
                    (stillListed
                        ? "The SD card delete operation failed: the file is still on the card: "
                        : "The SD card delete operation could not be confirmed: ") + queueVerdict.ErrorLine,
                    exchange.Lines,
                    queueVerdict.ErrorLine);
            }

            // Same rule as the read path, with one intended difference: a
            // directory that is not on the card is an empty list there and an
            // exception here, because it leaves "is the file I named gone?"
            // unanswered. Anything short of a whole listing must not become the
            // cached answer to "what is on the card?". This refresh follows a
            // DELETE, so the cache it overwrites is exactly what a caller
            // consults next to decide whether the file is gone -- and a partial
            // list makes every absence look confirmed. The cache is left
            // untouched rather than replaced with a list we know is short.
            if (!verdict.IsUsable)
            {
                throw verdict.Error!;
            }

            // The relist is the card on this call's connection; a replacement's cache is not its
            // to set (#1151).
            connection.EnsureCurrent();
            CacheListing(connection.Generation, listedFiles);
        }
        catch (OperationCanceledException ex) when (connection.IsLostConnection(ex))
        {
            throw connection.Lost(ex);
        }
        finally
        {
            // Only on the connection the stream was paused on (#1151).
            RestoreStreamingIfNeeded(wasStreaming, connection.EnsureCurrent);
        }
    }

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
    /// <see cref="PrepareSdInterface"/>, as for a list or a delete, and back through
    /// <see cref="PrepareWifiInterface"/>.
    /// </para>
    /// <para>
    /// The format holds the bus (<see cref="SdBusMode.Formatting"/>) from its claim to the
    /// hand-back, so other SD operations refuse in between. The wait is bounded by
    /// <see cref="SdFormatCompletionTimeout"/>. A device that does not know the query
    /// (<c>-113</c>) gets the hand-back at once, best effort. A cancellation or a timeout after the
    /// format command has gone out stops the wait but not the format: the card stays claimed
    /// (<see cref="SdBusMode.FormatUnfinished"/>) and a silenced stream stays stopped until a later
    /// SD operation sees the format over (<see cref="ResolveUnfinishedFormatAsync"/>), hands the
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
    internal async Task FormatSdCardAsync(CancellationToken cancellationToken = default)
    {
        // Read before the connection check, so a connection that ends anywhere after it shows as
        // a newer generation and a stream paused below is never resumed on its successor.
        var connection = Volatile.Read(ref _connectionGeneration);

        _host.EnsureConnected();

        // The board this format is for, kept with an unfinished format so a later connection to
        // a different board is never handed its cleanup (owner review on #1138). Only a serial
        // reported on this connection counts; a cached one may name the previous board.
        var board = BoardIdentifiedOn(connection);

        await ResolveUnfinishedFormatAsync(cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();

        // Claimed for the whole format, the gaps between status polls included: the text-exchange
        // lock is free during a poll delay, and a list or delete that got in there would switch
        // SD storage off and the LAN on under the running format.
        var claimedFrom = ClaimBus(SdBusMode.Formatting);

        // And the other order: a file operation already past its guard (a list between its
        // "no card" rechecks, a download, an abandoned transfer still holding its gate) would go
        // on switching the bus and resume its stream under the format, so the format refuses.
        // The claim above comes first, so an operation arriving from here on is refused instead.
        if (Volatile.Read(ref _fileOperationsInFlight) > 0 || _sdDownloadGate.CurrentCount == 0)
        {
            MoveBusMode(SdBusMode.Formatting, claimedFrom);
            throw new SdCardBusyException(Array.Empty<string>());
        }

        var wasStreaming = false;
        var formatSent = false;
        var formatOver = false;

        try
        {
            // Every command this format sends is for the connection it started on, so each send
            // point checks that connection is still the one up, right before it sends (owner
            // review on #1138): a reconnect anywhere in between must not hand the replacement
            // board a stream stop, a bus switch or, worst, the FORmat that erases its card.
            ThrowIfConnectionReplaced(connection, formatSent: false);
            wasStreaming = PauseStreamingForSdOperation();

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
                    queueWasEmpty = await ReadErrorQueueAsync(
                            () => ThrowIfConnectionReplaced(connection, formatSent: false), ct)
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
                        prepareAsync: token => PrepareSdInterfaceAndSettleAsync(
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
            var replaced = connection != Volatile.Read(ref _connectionGeneration);
            if (replaced && !formatSent)
            {
                // The connection this format started on is gone and nothing was formatted. The
                // hand-back commands belong to that connection, not to its replacement: only the
                // record is released.
                MoveBusMode(SdBusMode.Formatting, SdBusMode.LanActive);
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
                // until a later SD operation sees the format over (ResolveUnfinishedFormatAsync).
                Volatile.Write(ref _unfinishedFormatPausedStreamOn, wasStreaming ? connection : 0);
                Volatile.Write(ref _unfinishedFormatOn, connection);
                Volatile.Write(ref _unfinishedFormatBoard, board);
                MoveBusMode(SdBusMode.Formatting, SdBusMode.FormatUnfinished);
            }
        }
    }

    /// <summary>What a <see cref="FormatSdCardAsync"/> wait ended on.</summary>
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
    /// The connection (<see cref="_connectionGeneration"/>) on which the format a cancelled or
    /// timed-out <see cref="FormatSdCardAsync"/> left <see cref="SdBusMode.FormatUnfinished"/>
    /// silenced a live stream, or 0 when it silenced none. The stream comes back once the format
    /// is seen over, and only if that connection is still the one up.
    /// </summary>
    private int _unfinishedFormatPausedStreamOn;

    /// <summary>
    /// The connection (<see cref="_connectionGeneration"/>) an unfinished format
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
    /// otherwise the card stays claimed, and the caller's <see cref="IsBusHeld"/> guard refuses.
    /// </summary>
    /// <remarks>
    /// On a later connection the check only goes ahead when that connection is to the same board,
    /// identified by the serial number a status reported on that connection. A different board,
    /// or one that has not identified itself on that connection yet,
    /// never owned the format: the claim is released locally and that board is sent nothing, so
    /// a status query, an SD disable or a LAN enable never interrupts what it is doing (owner
    /// review on #1138).
    /// </remarks>
    private async Task ResolveUnfinishedFormatAsync(CancellationToken cancellationToken)
    {
        // Taken back to Formatting while asking, so a second caller arriving meanwhile is refused
        // rather than asking too.
        if (!MoveBusMode(SdBusMode.FormatUnfinished, SdBusMode.Formatting))
        {
            return;
        }

        // The connection this check asks on. A reply that arrives after it was replaced is not
        // taken as an answer, and the hand-back only goes to this connection (owner review on
        // #1138): the card stays claimed, and the next SD operation asks the board then up.
        var queriedOn = Volatile.Read(ref _connectionGeneration);

        if (queriedOn != Volatile.Read(ref _unfinishedFormatOn)
            && !IsBoardUp(Volatile.Read(ref _unfinishedFormatBoard), queriedOn))
        {
            // A reconnect to a board that did not own the format: release the claim, send nothing.
            Interlocked.Exchange(ref _unfinishedFormatPausedStreamOn, 0);
            MoveBusMode(SdBusMode.Formatting, SdBusMode.LanActive);
            return;
        }

        var formatOver = false;
        try
        {
            var reply = await _host.ExecuteTextCommandAsync(
                () => _host.Send(ScpiMessageProducer.GetSdFormatStatus),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            formatOver = IsCurrentConnection(queriedOn)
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
                MoveBusMode(SdBusMode.Formatting, SdBusMode.FormatUnfinished);
            }
        }
    }

    /// <summary>
    /// True when a status on <paramref name="connection"/> reported <paramref name="serialNumber"/>,
    /// and that is a real serial number. A board that has not yet reported one on this connection
    /// is not identified, whatever the cached metadata still says.
    /// </summary>
    private bool IsBoardUp(string? serialNumber, int connection) =>
        !string.IsNullOrEmpty(serialNumber)
        && string.Equals(serialNumber, BoardIdentifiedOn(connection), StringComparison.Ordinal);

    /// <summary>True when the reply's last error is <c>-113</c>: the device does not know the query.</summary>
    private static bool IsUndefinedHeaderReply(IReadOnlyList<string> reply) =>
        ScpiResponseClassifier.GetLastScpiErrorLine(reply) is { } error
        && ScpiResponseClassifier.TryExtractErrorCode(error, out var code)
        && code == ScpiErrorCodeUndefinedHeader;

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
    /// from the replacement says nothing about this format (owner review on #1138).
    /// </exception>
    private async Task<(SdFormatOutcome Outcome, IReadOnlyList<string> Reply, string? Refusal)> WaitForFormatToFinishAsync(
        IReadOnlyList<string> firstReply, bool queueWasEmpty, int connection, CancellationToken cancellationToken)
    {
        var start = Clock.GetTimestamp();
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
                var refused = verdict.IsRefusal && verdict.ErrorCode != ScpiErrorCodeUndefinedHeader;

                // The volunteered line is preferred for the message while the firmware prints one,
                // as for the storage query; the queue's reply stands in for it once it does not.
                var error = refused
                    ? ScpiResponseClassifier.GetLastScpiErrorLine(reply) ?? verdict.ErrorLine
                    : null;

                if (ContainsNoSdCardMarker(reply) || verdict.ErrorCode == ScpiErrorCodeHardwareMissing)
                {
                    return (SdFormatOutcome.NoCard, reply, error ?? refusal);
                }

                refusal = error ?? refusal;

                // A refusal the queue confirmed, the drain having read it empty first, is this
                // call's own whatever the status says next: the device refuses a second format
                // while one runs, and FORmat? then reports the earlier one (Codex review on #1138).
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

            if (Clock.GetElapsedTime(start) >= SdFormatCompletionTimeout)
            {
                return (SdFormatOutcome.StillRunning, reply, null);
            }

            await Task.Delay(SdFormatPollInterval, Clock, cancellationToken).ConfigureAwait(false);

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
        if (Volatile.Read(ref _connectionGeneration) != connection)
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
    /// released (owner review on #1138).
    /// </param>
    private void ReleaseBusAfterFormat(bool resumeStream, int connection)
    {
        try
        {
            if (_host.IsConnected && IsCurrentConnection(connection))
            {
                _host.Send(ScpiMessageProducer.DisableStorageSd);

                if (_host.IsUsbConnection && IsCurrentConnection(connection))
                {
                    _host.Send(ScpiMessageProducer.EnableNetworkLan);
                }
            }
        }
        catch
        {
            // The link went between the check and the send: nothing left to hand back to.
        }

        MoveBusMode(SdBusMode.Formatting, SdBusMode.LanActive);

        if (IsCurrentConnection(connection))
        {
            RestoreStreamingIfNeeded(resumeStream);
        }
    }

    /// <summary>True while <paramref name="connection"/> is still the connection that is up.</summary>
    private bool IsCurrentConnection(int connection) =>
        Volatile.Read(ref _connectionGeneration) == connection;

    /// <summary>
    /// Downloads a file from the device's SD card, over USB or over WiFi/TCP.
    /// </summary>
    /// <param name="fileName">The file to download: its <see cref="SdCardFileInfo.RelativePath"/>, or a bare file name that <see cref="ResolveListedFileName"/> resolves against the last listing.</param>
    /// <param name="destinationStream">The stream to write file contents to.</param>
    /// <param name="progress">Optional progress reporting.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Metadata about the downloaded file. Its <see cref="SdCardDownloadResult.FileName"/> is the name the caller passed.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="FeatureNotSupportedException">Thrown over a WiFi/TCP transport when the firmware predates SD-over-WiFi file transfer.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when the filename is null, empty, or contains invalid characters, or is a bare name
    /// that more than one bucket folder in the last listing holds; nothing is sent then.
    /// </exception>
    /// <exception cref="SdCardEmptyTransferException">
    /// Thrown when the device serves a marker-only (0-byte) transfer across all retry attempts
    /// for a file the last <see cref="GetSdCardFilesAsync"/> listing reported as non-empty (or
    /// whose listed size is unknown), indicating its SD subsystem is not ready. A file the
    /// listing reports as 0 bytes downloads successfully as a legitimate empty file.
    /// On firmware v3.9.0+ the device's error queue is read first, and a reason found there
    /// raises <see cref="SdCardFileNotFoundException"/> or <see cref="SdCardFilesystemException"/>
    /// instead; the same read applies to a listed 0-byte file.
    /// </exception>
    /// <exception cref="SdCardFileNotFoundException">
    /// Thrown on firmware v3.9.0+ when the device could not open the file because the name does
    /// not lead to one: it is not on the card (<c>-256</c>) or the device rejected the name
    /// (<c>-257</c>). On older firmware the same request raises
    /// <see cref="SdCardEmptyTransferException"/>, because the device reports nothing more.
    /// </exception>
    /// <exception cref="SdCardFilesystemException">
    /// Thrown on firmware v3.9.0+ when the device could not open the file because its storage is
    /// unusable (<c>-250</c>): no card mounted, access denied, or out of file handles.
    /// </exception>
    /// <exception cref="SdCardTransferErrorException">
    /// Thrown when the device ends the transfer with the transfer-error marker it gained in
    /// firmware v3.7.3 — it hit a read error part-way through the file. What was written to
    /// <paramref name="destinationStream"/> is genuine but partial file content, and unlike the
    /// stall it replaces, it names the device rather than the transport as the cause.
    /// </exception>
    /// <exception cref="SdCardTruncatedTransferException">
    /// Thrown when the transfer ends at the end-of-file marker with fewer bytes than the last
    /// <see cref="GetSdCardFilesAsync"/> listing reported for the file — the device served a
    /// short reply, such as a SCPI error line, in place of the file. Anything already written
    /// to <paramref name="destinationStream"/> is not the file and must be discarded.
    /// </exception>
    /// <exception cref="SdCardNotPresentException">
    /// Thrown when the device still answers "No SD Card Detected" after asking again three times
    /// over about 6 s. Nothing is written to the destination stream in that case.
    /// </exception>
    /// <exception cref="SdCardTransferStalledException">
    /// Thrown when the transfer stops making progress before the end-of-file marker arrives:
    /// the transport returned an empty read, closed, or — the only signal a socket gives —
    /// went quiet for longer than <see cref="DaqifiStreamingDevice.SdCardTransferIdleTimeout"/> —
    /// or when the download does not finish within
    /// <see cref="DaqifiStreamingDevice.SdCardDownloadTimeout"/>
    /// (<see cref="SdCardTransferStallReason.TransferTimeout"/>).
    /// That deadline is enforced by this method itself, so it still applies when the transfer
    /// is parked in a call that cannot observe a cancellation token (#399).
    /// Also thrown, with <see cref="SdCardTransferStallReason.TransportClosed"/>, as soon as the
    /// device's connection ends while the download runs (#1102): after a grace of about a second,
    /// in which a transfer that already has its end-of-file marker can finish, the transfer is
    /// abandoned as on a timeout, without waiting for either limit.
    /// </exception>
    /// <exception cref="SdCardBusyException">
    /// Thrown when the device is logging to the SD card, or an earlier download is still in
    /// flight or was abandoned and still holds the transport.
    /// </exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is canceled.</exception>
    /// <remarks>
    /// The transfer holds the device's operation lock for its whole duration (#493), so while it
    /// runs a text query from another thread waits and a <see cref="DaqifiDevice.Send{T}"/> from
    /// another thread is deferred and replayed afterwards. That is what keeps a status poll from
    /// putting a second reader on the stream, and a stray command's reply out of the file's
    /// bytes. The cost is that an unrelated query on another thread can now wait for the whole
    /// download rather than corrupting it; pass it a cancellation token if it cannot.
    /// <para>
    /// On a timeout — or a cancellation the parked transfer cannot itself observe — the
    /// in-flight transfer is <b>abandoned</b> rather than awaited: it may be blocked in native
    /// serial I/O that no token can interrupt, and waiting for it is the hang this method
    /// exists to bound. The abandoned transfer's token is cancelled first, so it unwinds at
    /// its next token check — but that check is only reached once whatever it is blocked in
    /// returns, which may be never. Two consequences for callers: it can still write to
    /// <paramref name="destinationStream"/> after this method has thrown, so the stream must
    /// not be reused for anything else; and the device is left mid-<c>SD:GET</c> with its
    /// reader stopped, so reconnecting (or power-cycling, if its SD subsystem is
    /// genuinely wedged) is the reliable way to resume normal operation.
    /// </para>
    /// <para>
    /// An abandoned transfer also still holds the operation lock. Its token is cancelled on the
    /// way out, so the usual case — a read that returns late — unwinds at its next token check
    /// and releases it. A read that never returns keeps the lock, and keeps the transport stream
    /// with it: a text query blocked on that lock is blocked on a stream nothing could safely
    /// have used anyway, and the reconnect this case already calls for is what clears it.
    /// </para>
    /// <para>
    /// The transfer itself puts the bus back (SD off, and over USB LAN on) before it releases the
    /// lock, so an abandoned one does it when it unwinds, not when this method throws. After a
    /// cancellation that is once the device sends no more of the file, which the transfer reads and
    /// throws away: the device refuses <c>SYSTem:STORage:SD:ENAble 0</c> until then (#1215). Over USB
    /// it is told to stop, from firmware v3.5.0 (<see cref="DeviceFeature.SdTransferAbort"/>); an
    /// older one sends the file to its end. What the caller sends or asks meanwhile waits for that.
    /// If the device goes quiet and it cannot be confirmed that the file has ended, Core closes the
    /// link: the device goes to <see cref="DeviceState.Lost"/>, and has to be
    /// connected again. A transfer whose read never returns, or whose connection ended, puts nothing
    /// back. A live stream that this download paused is not started again after an abandoned
    /// transfer. On every other outcome it is.
    /// </para>
    /// <para>
    /// Until an abandoned transfer unwinds it still owns the transport, so a further download
    /// on the same device waits for one that is reading the rest of a cancelled file, and
    /// otherwise fails fast with <see cref="SdCardBusyException"/> rather than
    /// putting a second reader on the same stream. A caller looping over many files against a
    /// wedged card therefore gets one timeout and then immediate, cheap failures — not a
    /// growing pile of blocked threads.
    /// </para>
    /// </remarks>
    internal Task<SdCardDownloadResult> DownloadSdCardFileAsync(
        string fileName,
        Stream destinationStream,
        IProgress<SdCardTransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => DownloadSdCardFileAsync(fileName, destinationStream, progress, options: null, cancellationToken);

    /// <inheritdoc cref="DownloadSdCardFileAsync(string, Stream, IProgress{SdCardTransferProgress}?, CancellationToken)"/>
    /// <param name="fileName">The file to download: its <see cref="SdCardFileInfo.RelativePath"/>, or a bare file name that <see cref="ResolveListedFileName"/> resolves against the last listing.</param>
    /// <param name="destinationStream">The stream to write file contents to.</param>
    /// <param name="progress">Optional progress reporting.</param>
    /// <param name="options">The download's options, or <c>null</c> for the defaults.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    internal async Task<SdCardDownloadResult> DownloadSdCardFileAsync(
        string fileName,
        Stream destinationStream,
        IProgress<SdCardTransferProgress>? progress,
        SdCardDownloadOptions? options,
        CancellationToken cancellationToken)
    {
        // Read before the connection check, so a connection that ends anywhere after it (inside
        // the defensive stream stop below, say) shows as a newer generation, and the download
        // never sends its GET to a board that reconnected in its place (owner review on #1135).
        var connection = Volatile.Read(ref _connectionGeneration);

        _host.EnsureConnected();

        // Over WiFi/TCP this requires firmware newer than v3.10.0 (SdOverWifiMinFirmware: the
        // #598/#599 SPI arbitration plus the firmware#1380 TCP wedge); over USB it is always
        // available on SD-capable firmware. Older firmware over WiFi gets a typed
        // FeatureNotSupportedException instead of the old blanket USB-only rejection (ADR 0001).
        EnsureSdFileTransferSupportedOnTransport();

        ScpiMessageProducer.ValidateSdFileName(fileName);
        ArgumentNullException.ThrowIfNull(destinationStream);

        // The path every GET below asks for, and the one its listed size and any exception name
        // (issue #1174). The result still reports the name the caller passed.
        var requestedFileName = fileName;
        fileName = ResolveListedFileName(fileName, connection);

        cancellationToken.ThrowIfCancellationRequested();

        await ResolveUnfinishedFormatAsync(cancellationToken).ConfigureAwait(false);

        using var fileOperation = EnterFileOperation();

        var received = new ReceivedByteCounter(progress);

        // Run ahead of every command this download sends, the defensive stop through to the
        // stream restore, including each one inside the bus switch and the helpers' retries: a
        // connection replaced at any point stops the download before the next command, so the
        // replacement board's SD, LAN and stream state are never touched (owner review on #1135).
        void EnsureOnStartingConnection() => ThrowIfDownloadConnectionReplaced(connection, fileName, received.Bytes);

        EnsureOnStartingConnection();
        var wasStreaming = PauseStreamingForSdOperation();

        // The download's own elapsed clock (issue #637): it feeds the receiver's remaining
        // budget below and the duration reported on the result, and both are counted in the
        // seconds-to-minutes range SdCardDownloadTimeout allows.
        var clock = Clock;
        var startedAt = clock.GetTimestamp();
        long fileSize = 0;
        var budget = _host.SdCardDownloadTimeout;

        // Set when the transfer was given up on and left running (#399/#401). Read only by the
        // restore below, on this same async flow.
        var workerAbandoned = false;

        // From firmware v3.9.0 an empty reply is not the whole answer: a file the device could
        // not open also ends with a bare EOF marker, and the device queues the reason on this
        // transport (#959). Below it the queue never says why, so it is not read.
        var readsOpenFailure = _host.Supports(DeviceFeature.SdGetOpenFailureError);

        // Completed with a failure on this side of the link, while the device may still be sending.
        var failedBeforeTheEnd = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Whether this download switched the bus to the SD card, and so has a switch to undo. One
        // that stopped before it, such as when echo could not be confirmed off, leaves the
        // interface as the caller had it.
        var busSwitched = false;

        // Whether the end of a transfer that was given up was asked for with SD commands.
        var askedForCardState = false;

        try
        {
            await RunWithHardDeadlineAsync(
                // One operation from echo-off to the end of the capture on both paths, so no other
                // caller's command (an echo-on among them) lands in between (#1083). Abandonable,
                // so a disconnect after the worker is given up on does not wait for it (#1097).
                (token, abandonedSignal) => _host.RunAbandonableExclusiveAsync(
                    DownloadAndRestoreBusAsync,
                    abandonedSignal,
                    token),
                budget,
                fileName,
                () => received.Bytes,
                connection,
                cancellationToken,
                onWorkerAbandoned: () => workerAbandoned = true,
                failedBeforeTheEnd.Task).ConfigureAwait(false);

            // The bus goes back inside the same block, by the worker, which is the one that knows
            // when the link is free: a caller that gave up on it is long gone (#1215). So no other
            // operation can start on the card in between either.
            async Task DownloadAndRestoreBusAsync(CancellationToken token)
            {
                try
                {
                    await (readsOpenFailure ? DownloadReadingOpenFailureAsync(token) : DownloadAsync(token))
                        .ConfigureAwait(false);
                }
                finally
                {
                    if (busSwitched)
                    {
                        RestoreBusAfterDownload();
                    }

                    if (askedForCardState)
                    {
                        await ForgetRefusalsAsync().ConfigureAwait(false);
                    }
                }
            }

            // Each time the device refused to switch the card off, it queued an error. None of them
            // is the answer to what the caller does next.
            async Task ForgetRefusalsAsync()
            {
                try
                {
                    await ReadErrorQueueToEmptyAsync(EnsureOnStartingConnection, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // Best effort; the transfer's own failure stands.
                }
            }

            async Task EndTransferAsync(SdCardFileReceiver receiver, Exception failure, CancellationToken token)
            {
                _discardingRestOfFile = true;
                if (!token.IsCancellationRequested)
                {
                    failedBeforeTheEnd.TrySetResult(failure);
                }

                // A teardown closes the port under the reads here, and that is no link to close and to
                // report. The connection is read last, so that the state was that of this one.
                bool IsStillConnected() =>
                    !_host.IsDisconnecting && _host.IsConnected
                    && Volatile.Read(ref _connectionGeneration) == connection;

                // Only over USB: an SD command during a stalled reply can silence a board on WiFi.
                Action? stopSending = null;
                Action? switchCardOffAndAsk = null;
                if (_host.IsUsbConnection)
                {
                    askedForCardState = true;
                    switchCardOffAndAsk = () =>
                    {
                        SendOnStartingConnection(ScpiMessageProducer.DisableStorageSd);
                        SendOnStartingConnection(ScpiMessageProducer.GetStorageSdEnabled);
                    };
                    if (_host.Supports(DeviceFeature.SdTransferAbort))
                    {
                        stopSending = () => SendOnStartingConnection(ScpiMessageProducer.AbortSdTransfer);
                    }
                }

                void SendOnStartingConnection(IOutboundMessage<string> command)
                {
                    EnsureOnStartingConnection();
                    _host.Send(command);
                }

                var ended = await receiver
                    .DiscardRestOfReplyAsync(stopSending, switchCardOffAndAsk, budget, IsStillConnected)
                    .ConfigureAwait(false);
                if (ended || !IsStillConnected())
                {
                    return;
                }

                try
                {
                    await _host.CloseUnusableLinkAsync(
                        $"The device may still be sending '{fileName}' after its download ended early, so the "
                        + "connection was closed. Connect the device again.").ConfigureAwait(false);
                }
                catch
                {
                    // A port that does not close cleanly is reported by the transport.
                }
            }

            // Not on a connection that replaced the one the download started on: that board never
            // had its bus switched by this download (owner review on #1135). Each command checks
            // again, so a replacement that arrives part-way through gets none of the rest.
            void RestoreBusAfterDownload()
            {
                if (!_host.IsConnected || Volatile.Read(ref _connectionGeneration) != connection)
                {
                    return;
                }

                try
                {
                    PrepareWifiInterfaceGuarded(EnsureOnStartingConnection);
                }
                catch
                {
                    // Best-effort; the device may have disconnected or been replaced. A completed
                    // file is still returned, and a failure is not replaced by this one.
                }
            }

            // The v3.9.0+ download. All of it runs in one exclusive block, so no other caller's
            // command lands between the GET and the reads of the error queue around it: a query
            // could take the GET's error off the queue, and a failing command could add its own.
            async Task DownloadAsync(CancellationToken token)
            {
                // Inside the operation lock, each command checks the connection first: a
                // reconnect since the download started must not get even the echo query.
                await EnsureDeviceEchoOffAsync(EnsureOnStartingConnection, token).ConfigureAwait(false);
                await ReceiveSdFileAsync(attempt: 0, token).ConfigureAwait(false);
            }

            async Task DownloadReadingOpenFailureAsync(CancellationToken token)
            {
                // Echo first (#1083): with it on, every command below would be repeated into the
                // raw capture ahead of the file. And not even that once the connection was replaced.
                await EnsureDeviceEchoOffAsync(EnsureOnStartingConnection, token).ConfigureAwait(false);

                // Empty the queue before the GET, so what it holds afterwards came from this
                // download and not from an earlier command (a stale -256 would turn a legitimately
                // empty file into "not found"). Read with SYSTem:ERRor? rather than cleared with
                // *CLS, which would also reset the status and event registers. Only a read that
                // reached "No error" is a boundary: one that stopped early may have left an older
                // entry behind, and then nothing read after the GET is blamed on it.
                // Every query below reaches the board only while it is still the one the download
                // started on: each one checks first.
                var boundaryConfirmed = await ReadErrorQueueToEmptyAsync(EnsureOnStartingConnection, token).ConfigureAwait(false);

                var emptyRetries = 0;
                var noCardRechecks = 0;
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        await ReceiveSdFileAsync(attempt, token).ConfigureAwait(false);
                    }
                    // The same one retry as below v3.9.0 (#264), but in a capture of its own,
                    // because the queue can only be read between captures. The read gives the
                    // retry its own clean queue: the first attempt's error is not its answer.
                    catch (SdCardEmptyTransferException) when (emptyRetries < SD_LIST_MAX_RETRIES)
                    {
                        emptyRetries++;
                        boundaryConfirmed = await ReadErrorQueueToEmptyAsync(EnsureOnStartingConnection, token).ConfigureAwait(false);
                        continue;
                    }
                    // Read the device's reason for an empty reply before blaming the SD subsystem.
                    catch (SdCardEmptyTransferException)
                    {
                        if (await IsNoCardToRecheckAsync().ConfigureAwait(false))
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
                        if (await IsNoCardToRecheckAsync().ConfigureAwait(false))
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
                    if (fileSize == 0 && await IsNoCardToRecheckAsync().ConfigureAwait(false))
                    {
                        continue;
                    }

                    break;
                }

                // Reads the queue after a GET that drew no file bytes and throws the open failure
                // it holds. A no-card answer there goes through the same recheck schedule as
                // today's in-band answer (#1077), wherever the empty reply came from (Codex review
                // on #1173): true means the wait is done and the queue read empty again, for the
                // GET to go out once more in a capture of its own.
                async Task<bool> IsNoCardToRecheckAsync()
                {
                    try
                    {
                        await ThrowIfSdGetOpenFailedAsync(fileName, boundaryConfirmed, EnsureOnStartingConnection, token).ConfigureAwait(false);
                        return false;
                    }
                    catch (SdCardNotPresentException) when (noCardRechecks < SD_NO_CARD_MAX_RECHECKS)
                    {
                        noCardRechecks++;
                        await Task.Delay(SdNoCardRecheckDelay * noCardRechecks, Clock, token).ConfigureAwait(false);
                        boundaryConfirmed = await ReadErrorQueueToEmptyAsync(EnsureOnStartingConnection, token).ConfigureAwait(false);
                        return true;
                    }
                }
            }

            SdCardFileReceiver NewReceiver(Stream stream) => new(
                stream,
                zeroLengthReadMeansClosed: !_host.IsUsbConnection,
                idleTimeout: options?.IdleTimeout ?? _host.SdCardTransferIdleTimeout,
                asyncReadsIgnoreCancellation: _host.AsyncReadsIgnoreCancellation);

            async Task ReceiveSdFileAsync(int attempt, CancellationToken token)
            {
                await _host.ExecuteRawCaptureAsync(async (stream, ct) =>
                {
                    // Prepare SD card interface. Transport-aware: over USB it hands the shared
                    // SPI bus to the card, over WiFi/TCP it leaves the LAN up because the reply
                    // comes back over that very connection (#598/#599). A v3.9.0+ retry finds
                    // the bus already prepared by the first attempt.
                    if (attempt == 0)
                    {
                        busSwitched = true;
                        PrepareSdInterfaceGuarded(EnsureOnStartingConnection);
                    }

                    // Let the interface switch settle before the card is asked for anything —
                    // the same wait the LIST/DELETE/space exchanges take for the same reason.
                    await Task.Delay(SdInterfaceSettleDelay, Clock, ct).ConfigureAwait(false);

                    // Send the SCPI command to request the file, and only on the connection the
                    // download started on: each GET below checks first (owner review on #1135).
                    EnsureOnStartingConnection();
                    _host.Send(ScpiMessageProducer.GetSdFile(fileName));

                    // Receive the file data. A marker-only (0-byte) transfer for a file the
                    // listing reports as non-empty means the device's SD subsystem wasn't ready
                    // when it opened the file - the same kind of transient condition
                    // GetSdCardFilesAsync's LIST retry already absorbs - so retry the GET a
                    // bounded number of times before giving up (see #264). Passing the listed
                    // size keeps that retry off a genuinely 0-byte file, which is a legitimate
                    // empty download rather than a wedged subsystem (#398 gap 2).
                    // The receiver is told what its transport's silence means. Over USB serial a
                    // zero-length read is the per-read ReadTimeout firing on a device that is
                    // merely quiet; over TCP it is the peer's FIN and nothing else, and the
                    // socket keeps reporting itself readable either way. Over TCP the socket
                    // also never surfaces silence at all — ReadAsync ignores the receive
                    // timeout — so the inactivity window is the only thing standing between a
                    // device that stopped answering and the full 30-minute budget (#327).
                    // A reply that never starts gets that same window and no shorter one: a
                    // healthy GET can be slow to send its first byte, and the error queue cannot
                    // be asked why while the GET may still be answering, because the query's
                    // reply could land inside the file (Codex review on #1173).
                    var receiver = NewReceiver(stream);
                    var listedFileSizeBytes = TryGetListedFileSize(fileName, connection);
                    long bytesReceived;
                    var retries = 0;
                    var noCardRechecks = 0;
                    while (true)
                    {
                        try
                        {
                            // Each attempt gets what is left of the overall budget, never a
                            // fresh full one: retries must not be able to push the total past
                            // the deadline the caller was promised.
                            bytesReceived = await receiver.ReceiveAsync(
                                destinationStream,
                                fileName,
                                received,
                                timeout: RemainingBudget(budget, clock.GetElapsedTime(startedAt)),
                                cancellationToken: ct,
                                listedFileSizeBytes: listedFileSizeBytes).ConfigureAwait(false);
                            break;
                        }
                        // A read the link's loss failed is the closed transport it is, with what
                        // arrived before it, not a bare IOException (#1102). Only the receiver's
                        // own read failure: a destination write that failed is the caller's to
                        // see unchanged, and a read failure the receiver absorbed (closure after
                        // the end-of-file marker) never reaches here.
                        catch (Exception ex) when (receiver.IsTransportReadFailure(ex))
                        {
                            throw SdCardTransferStalledException.ForLostConnection(fileName, received.Bytes, ex);
                        }
                        // Only the marker-only case is retried. A SHORT transfer
                        // (SdCardTruncatedTransferException, #539) is not, even though it is
                        // the same kind of transient device condition: by then those bytes
                        // have already been written to the caller's destinationStream, which
                        // this method cannot rewind, so a second attempt would append to the
                        // garbage rather than replace it and could land on the listed size by
                        // sheer accumulation. Letting it out is the honest answer — the caller
                        // discards the stream and retries the download. A transfer that ended
                        // on the device's own read-error marker (SdCardTransferErrorException,
                        // #720) is left alone for the same reason. On v3.9.0+ the retry is the
                        // caller's, in a capture of its own (see above).
                        catch (SdCardEmptyTransferException) when (!readsOpenFailure && retries < SD_LIST_MAX_RETRIES)
                        {
                            retries++;
                            await Task.Delay(SdInterfaceSettleDelay, Clock, ct).ConfigureAwait(false);
                            EnsureOnStartingConnection();
                            _host.Send(ScpiMessageProducer.GetSdFile(fileName));
                        }
                        catch (SdCardNotPresentException) when (noCardRechecks < SD_NO_CARD_MAX_RECHECKS)
                        {
                            // The device answers presence from its last card-detect poll, and can
                            // say "No SD Card Detected" for a card that is there. A listing asks
                            // again on the same schedule before believing it (#896); so does a
                            // download (#1077). The receiver kept the answer out of the caller's
                            // stream, so the retry starts on an untouched destination.
                            noCardRechecks++;
                            await Task.Delay(SdNoCardRecheckDelay * noCardRechecks, Clock, ct).ConfigureAwait(false);
                            EnsureOnStartingConnection();
                            _host.Send(ScpiMessageProducer.GetSdFile(fileName));
                        }
                        // The transfer is over for us and not for the device. What it still sends
                        // is read here, before the reader is back on the stream and before the bus
                        // is put back, which the device refuses until it has sent it all (#1215).
                        catch (Exception ex) when (LeavesRestOfFileOnLink(ex, receiver, readsOpenFailure, _host.IsUsbConnection))
                        {
                            await EndTransferAsync(receiver, ex, ct).ConfigureAwait(false);
                            throw;
                        }
                    }

                    fileSize = bytesReceived;
                }, token).ConfigureAwait(false);
            }
        }
        finally
        {
            // The worker has put the bus back. The stream this download paused starts again here
            // (#533), but not when the worker was abandoned: it is still alive and still owns the
            // transport (#399/#401), and by the time it is done the caller may have stopped
            // streaming on purpose. Nor on a connection that replaced the one the download started
            // on (owner review on #1135).
            if (!workerAbandoned && _host.IsConnected && Volatile.Read(ref _connectionGeneration) == connection)
            {
                RestoreStreamingIfNeeded(wasStreaming, EnsureOnStartingConnection);
            }
        }

        return new SdCardDownloadResult
        {
            FileName = requestedFileName,
            SizeInBytes = fileSize,
            Duration = clock.GetElapsedTime(startedAt)
        };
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
    /// The path an <c>SD:GET</c> or <c>SD:DELete</c> sends for <paramref name="fileName"/>,
    /// resolved against the most recent directory listing (issue #1174).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Once the log directory is full the firmware writes new files into a bucket folder
    /// (<c>P001/</c>, firmware #689), and opens such a file only by that path: the bare name
    /// callers see in <see cref="SdCardFileInfo.FileName"/>, and get back in
    /// <see cref="SdCardRecording.FileName"/>, is answered "File name not found". So:
    /// </para>
    /// <list type="bullet">
    /// <item>A name that is a listed entry's <see cref="SdCardFileInfo.RelativePath"/> is sent as
    /// it is. A file at the top of the log directory wins over a same-named bucket file.</item>
    /// <item>A bare name (no <c>/</c>) that exactly one listed entry has as its
    /// <see cref="SdCardFileInfo.FileName"/> is sent as that entry's path.</item>
    /// <item>A bare name more than one entry has is not guessed at: the call fails with an
    /// <see cref="ArgumentException"/> naming every candidate path, before anything is sent.</item>
    /// <item>Anything else, including every name when nothing has been listed on this connection,
    /// is sent unchanged.</item>
    /// </list>
    /// <para>
    /// Names are compared without case, as the card's FAT filesystem does. The rule is the one the
    /// MCP server's <c>download_sd_file</c> and <c>delete_sd_file</c> apply. The listing is
    /// snapshotted, as in <see cref="TryGetListedFileSize"/>; no device round-trip is made. A
    /// listing read on an earlier connection is not used: after a reconnect the board, or its
    /// card, may not be the one that was listed.
    /// </para>
    /// </remarks>
    /// <param name="fileName">The name the caller passed, already validated.</param>
    /// <param name="generation">The connection the operation is bound to.</param>
    /// <exception cref="ArgumentException">More than one listed entry has the bare name.</exception>
    private string ResolveListedFileName(string fileName, int generation)
    {
        var listedFiles = ListingFor(generation);

        if (fileName.Contains('/')
            || listedFiles.Any(f => string.Equals(f.RelativePath, fileName, StringComparison.OrdinalIgnoreCase)))
        {
            return fileName;
        }

        var byName = listedFiles
            .Where(f => string.Equals(f.FileName, fileName, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (byName.Length > 1)
        {
            throw new ArgumentException(
                $"More than one file on the SD card is named '{fileName}'. Pass the path of the one you mean: "
                + string.Join(", ", byName.Select(f => f.RelativePath)) + ".",
                nameof(fileName));
        }

        if (byName.Length == 0)
        {
            return fileName;
        }

        // A path from the card's own listing, checked as a caller's name would be before it goes
        // into a command.
        var path = byName[0].RelativePath;
        ScpiMessageProducer.ValidateSdFileName(path);
        return path;
    }

    /// <summary>
    /// Looks up the size the most recent directory listing reported for a file. Returns null
    /// ("unknown", which the receiver treats conservatively) when no listing has been fetched
    /// on connection <paramref name="generation"/>, when the listing did not include this file or
    /// a size for it, or when more than one listed entry shares the name.
    /// </summary>
    /// <param name="fileName">The path the GET asks for.</param>
    /// <param name="generation">The connection the download is bound to.</param>
    private long? TryGetListedFileSize(string fileName, int generation)
    {
        // Snapshot the listing: it is replaced wholesale, so a concurrent refresh swaps the
        // reference rather than mutating what we enumerate.
        var listedFiles = ListingFor(generation);

        long? matchedSize = null;
        var matched = false;

        foreach (var file in listedFiles)
        {
            // Matched on the path the device opens, not the leaf name: two bucket folders can
            // hold the same leaf name, and a leaf name that only a bucket holds is not the file a
            // GET of that name reaches (issue #1174). FAT names are case-insensitive, so two
            // entries can still match; that is ambiguous and an over-confident size here would
            // wave through the very failure (a wedged subsystem serving nothing) the
            // empty-transfer guard exists to catch.
            if (!string.Equals(file.RelativePath, fileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (matched)
            {
                return null;
            }

            matched = true;
            matchedSize = file.SizeInBytes;
        }

        return matchedSize;
    }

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
    /// What it reads is blamed on the GET only when <paramref name="boundaryConfirmed"/>: the read
    /// before that GET, in the same exclusive block, reached "No error", so nothing older is on
    /// the queue. Otherwise an older entry may be among them, so the queue is still read, to take
    /// the GET's own error off it, but not classified, and the download's own answer stands.
    /// </para>
    /// <para>
    /// Best effort (see <see cref="ReadErrorQueueAsync(CancellationToken)"/>): if the read itself fails, the
    /// download's own answer is still the right one.
    /// </para>
    /// </remarks>
    /// <exception cref="SdCardFileNotFoundException">The device reported -256 or -257.</exception>
    /// <exception cref="SdCardFilesystemException">The device reported -250.</exception>
    /// <exception cref="SdCardNotPresentException">The device reported -241, no card (issue #1171).</exception>
    private async Task ThrowIfSdGetOpenFailedAsync(
        string fileName, bool boundaryConfirmed, Action beforeEachQuery, CancellationToken cancellationToken)
    {
        var drain = await ReadErrorQueueAsync(beforeEachQuery, cancellationToken).ConfigureAwait(false);
        if (!boundaryConfirmed || drain is not { } read)
        {
            return;
        }

        var failure = ClassifySdGetOpenFailure(fileName, read.Entries);
        if (failure != null)
        {
            throw failure;
        }
    }

    /// <summary>
    /// Reads the device's SCPI error queue until it reports "No error". Returns what it held and
    /// whether it got that far, or <c>null</c> when the read itself failed.
    /// </summary>
    /// <remarks>
    /// Used on both sides of a v3.9.0+ <c>SD:GET</c> (#959): before it, to leave the queue
    /// empty, and after an empty reply, to find out why. Best effort. If the read fails (the link
    /// dropped, the device stopped answering), the download goes on to its own answer, so that
    /// failure is dropped. Cancellation is not: it belongs to the caller or to the download
    /// deadline. Nor is the download's connection check, <paramref name="beforeEachQuery"/>, run
    /// ahead of every query: a connection replaced part-way through the read stops it before the
    /// next query reaches the replacement board (owner review on #1135).
    /// </remarks>
    /// <param name="firstResponseTimeout">How long to wait for the first reply; <c>null</c> for the usual wait.</param>
    /// <param name="beforeEachQuery">Run ahead of every query; <c>null</c> for none.</param>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    private async Task<ErrorQueueDrainResult?> ReadErrorQueueAsync(
        TimeSpan? firstResponseTimeout, Action? beforeEachQuery, CancellationToken cancellationToken)
    {
        try
        {
            return await _host.DrainErrorQueueUntilEmptyAsync(SdGetErrorQueueDrainCap, firstResponseTimeout, cancellationToken, beforeEachQuery)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not SdCardTransferStalledException)
        {
            return null;
        }
    }

    /// <summary>
    /// <see cref="ReadErrorQueueAsync(TimeSpan?, Action?, CancellationToken)"/> with the usual
    /// first-reply wait and no per-query check.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    private Task<ErrorQueueDrainResult?> ReadErrorQueueAsync(CancellationToken cancellationToken)
        => ReadErrorQueueAsync(firstResponseTimeout: null, beforeEachQuery: null, cancellationToken);

    /// <summary>
    /// <see cref="ReadErrorQueueAsync(TimeSpan?, Action?, CancellationToken)"/> with no per-query
    /// check (the SD log start, issue #1086).
    /// </summary>
    /// <param name="firstResponseTimeout">How long to wait for the first reply; <c>null</c> for the usual wait.</param>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    private Task<ErrorQueueDrainResult?> ReadErrorQueueAsync(
        TimeSpan? firstResponseTimeout, CancellationToken cancellationToken)
        => ReadErrorQueueAsync(firstResponseTimeout, beforeEachQuery: null, cancellationToken);

    /// <summary>
    /// <see cref="ReadErrorQueueAsync(TimeSpan?, Action?, CancellationToken)"/> with the usual
    /// first-reply wait, running the download's connection check ahead of every query.
    /// </summary>
    /// <param name="beforeEachQuery">Run ahead of every query.</param>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    private Task<ErrorQueueDrainResult?> ReadErrorQueueAsync(
        Action beforeEachQuery, CancellationToken cancellationToken)
        => ReadErrorQueueAsync(firstResponseTimeout: null, beforeEachQuery, cancellationToken);

    /// <summary>How many times a download asks the device to turn echo off before giving up.</summary>
    private const int EchoOffAttempts = 3;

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
    private async Task EnsureDeviceEchoOffAsync(Action beforeEachAttempt, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> lastAnswer = Array.Empty<string>();
        for (var attempt = 0; attempt < EchoOffAttempts; attempt++)
        {
            // The download's connection check, ahead of every attempt, so an attempt after the
            // connection was replaced never reaches the replacement board.
            beforeEachAttempt();
            try
            {
                // The check goes inside the exchange too, ahead of each of its two sends.
                lastAnswer = await _host.TurnDeviceEchoOffAsync(cancellationToken, beforeEachAttempt).ConfigureAwait(false);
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
    /// Reads the error queue as the boundary ahead of a v3.9.0+ <c>SD:GET</c>, and returns
    /// whether it reached "No error". False when the read failed or stopped early.
    /// </summary>
    private async Task<bool> ReadErrorQueueToEmptyAsync(Action beforeEachQuery, CancellationToken cancellationToken)
    {
        var drain = await ReadErrorQueueAsync(beforeEachQuery, cancellationToken).ConfigureAwait(false);
        return drain?.ReachedEmpty == true;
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
    /// <see cref="ScpiErrorCodeHardwareMissing"/> is no card: strict-SCPI firmware queues it in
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
                case ScpiErrorCodeHardwareMissing:
                    return new SdCardNotPresentException(queuedErrors, entry);
            }
        }

        return null;
    }

    /// <summary>
    /// Downloads a file from the device's SD card, over USB or over WiFi/TCP, to a temporary file.
    /// </summary>
    /// <param name="fileName">The file to download: its <see cref="SdCardFileInfo.RelativePath"/>, or a bare file name that <see cref="ResolveListedFileName"/> resolves against the last listing.</param>
    /// <param name="progress">Optional progress reporting.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Metadata about the downloaded file, including the local file path.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="FeatureNotSupportedException">Thrown over a WiFi/TCP transport when the firmware predates SD-over-WiFi file transfer.</exception>
    /// <exception cref="ArgumentException">Thrown when the filename is null, empty, or contains invalid characters.</exception>
    /// <exception cref="SdCardBusyException">Thrown when the device is currently logging to SD card.</exception>
    internal Task<SdCardDownloadResult> DownloadSdCardFileAsync(
        string fileName,
        IProgress<SdCardTransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => DownloadSdCardFileAsync(fileName, progress, options: null, cancellationToken);

    /// <inheritdoc cref="DownloadSdCardFileAsync(string, IProgress{SdCardTransferProgress}?, CancellationToken)"/>
    /// <param name="fileName">The file to download: its <see cref="SdCardFileInfo.RelativePath"/>, or a bare file name that <see cref="ResolveListedFileName"/> resolves against the last listing.</param>
    /// <param name="progress">Optional progress reporting.</param>
    /// <param name="options">The download's options, or <c>null</c> for the defaults.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    internal async Task<SdCardDownloadResult> DownloadSdCardFileAsync(
        string fileName,
        IProgress<SdCardTransferProgress>? progress,
        SdCardDownloadOptions? options,
        CancellationToken cancellationToken)
    {
        var ext = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(ext)) ext = ".bin";
        var tempPath = Path.Combine(Path.GetTempPath(), $"daqifi_{Guid.NewGuid():N}{ext}");
        try
        {
            var fileStream = new FileStream(
                tempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 65536,
                useAsync: true);

            await using (fileStream.ConfigureAwait(false))
            {
                var result = await DownloadSdCardFileAsync(fileName, fileStream, progress, options, cancellationToken)
                    .ConfigureAwait(false);

                return result with { FilePath = tempPath };
            }
        }
        catch
        {
            try { File.Delete(tempPath); } catch { /* ignore cleanup failures */ }
            throw;
        }
    }


    /// <summary>
    /// Passes transfer progress on to the caller's reporter and remembers the last count, so a
    /// transfer that had to be abandoned can still say how much of the file arrived. Written by
    /// the transfer's thread and read by the one that gave up on it.
    /// </summary>
    private sealed class ReceivedByteCounter(IProgress<SdCardTransferProgress>? inner) : IProgress<SdCardTransferProgress>
    {
        private long _bytes;

        internal long Bytes => Volatile.Read(ref _bytes);

        public void Report(SdCardTransferProgress value)
        {
            Volatile.Write(ref _bytes, value.BytesReceived);
            inner?.Report(value);
        }
    }

    /// <summary>
    /// The part of <paramref name="budget"/> not yet consumed, floored at zero (a negative
    /// timeout is not a legal <see cref="CancellationTokenSource"/> delay).
    /// </summary>
    private static TimeSpan RemainingBudget(TimeSpan budget, TimeSpan elapsed)
    {
        var remaining = budget - elapsed;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    /// <summary>
    /// The instant the download is given up on regardless of what it is doing. It sits just
    /// past the cooperative <paramref name="budget"/> so that a transfer which IS observing
    /// its token still fails through the receiver's own timeout — which reports how many
    /// bytes arrived — and the hard deadline only decides the case where it is not.
    /// </summary>
    private static TimeSpan HardDeadlineFor(TimeSpan budget)
    {
        var graceMs = Math.Clamp(budget.TotalMilliseconds * 0.1, 100, 5000);
        return budget + TimeSpan.FromMilliseconds(graceMs);
    }

    /// <summary>
    /// How long a download waits for its worker after the device's connection ends, before it
    /// gives the worker up (#1102). Twice the receiver's end-of-file confirmation window, so a
    /// transfer that already has the marker finishes that confirmation, which a closing link
    /// answers at once, and keeps the file.
    /// </summary>
    private static readonly TimeSpan ConnectionEndedGrace = SdCardFileReceiver.EndOfFileConfirmationWindow * 2;

    /// <summary>
    /// Runs an SD download on a worker task and races it against a hard deadline, so neither
    /// the deadline nor the caller's cancellation depends on the transfer being somewhere it
    /// can observe a token (#399). On expiry the worker is abandoned rather than awaited. The
    /// device's connection ending is a third contender, and abandons the worker the same way
    /// (#1102).
    /// </summary>
    /// <param name="operation">
    /// The transfer. Receives a token cancelled by caller cancellation or the deadline, whichever
    /// comes first, and a second one cancelled only when the worker is abandoned. The second is
    /// for the operation lock: while it is cancelled, a teardown does not wait for this worker
    /// (#1097).
    /// </param>
    /// <param name="budget">The cooperative budget; the hard deadline is <see cref="HardDeadlineFor"/> of it.</param>
    /// <param name="fileName">Used only in the <see cref="SdCardTransferStalledException"/>.</param>
    /// <param name="bytesReceived">How much of the file has arrived so far, for the same exception.</param>
    /// <param name="connection">
    /// The connection generation the download read at its start. One that has already moved on
    /// counts as a connection that ended, like one that is down.
    /// </param>
    /// <param name="cancellationToken">The caller's token, observed by the race itself and not only by the worker.</param>
    /// <param name="onWorkerAbandoned">
    /// Invoked, before this method throws, when the worker is given up on while still running.
    /// Lets the caller skip any cleanup that would touch the transport the abandoned worker
    /// still owns.
    /// </param>
    /// <param name="failedBeforeTheEnd">
    /// Completes with the transfer's own failure when the worker goes on to read the rest of the
    /// file. The caller gets that failure after <see cref="FailedDownloadGrace"/> at the latest.
    /// </param>
    /// <exception cref="SdCardBusyException">
    /// Thrown when a previous download still owns <see cref="_sdDownloadGate"/> — it is either
    /// genuinely in flight or was abandoned and is still parked on the transport.
    /// </exception>
    private async Task RunWithHardDeadlineAsync(
        Func<CancellationToken, CancellationToken, Task> operation,
        TimeSpan budget,
        string fileName,
        Func<long> bytesReceived,
        int connection,
        CancellationToken cancellationToken,
        Action onWorkerAbandoned,
        Task<Exception> failedBeforeTheEnd)
    {
        // Checked before taking the gate so a cancelled caller neither acquires it nor gets an
        // answer about some other transfer.
        cancellationToken.ThrowIfCancellationRequested();

        // Fail fast rather than becoming a second reader on a stream an abandoned transfer
        // still holds, unless that transfer is on its way out.
        if (!await TryEnterDownloadGateAsync(budget, cancellationToken).ConfigureAwait(false))
        {
            // Cancellation wins when it raced the gate check — the same precedence the abandon
            // path below applies. The caller asked to stop; that is a truer answer than a
            // report about a different download.
            cancellationToken.ThrowIfCancellationRequested();

            throw new SdCardBusyException(
                "A previous SD card download is still in flight, or was abandoned after timing out and " +
                "is still parked on the transport. Reconnect the device before retrying.");
        }

        // Released exactly once, by whichever path is last to be done with the worker: the
        // finally below in the normal case, or the abandon-path continuation when the worker
        // finally unwinds. Interlocked because a worker that completes right at the deadline
        // boundary can reach both.
        var gateReleased = 0;
        void ReleaseGate()
        {
            if (Interlocked.Exchange(ref gateReleased, 1) != 0)
            {
                return;
            }

            _cancelledDownloadUnwinding = false;
            _discardingRestOfFile = false;

            try
            {
                _sdDownloadGate.Release();
            }
            catch (ObjectDisposedException)
            {
                // The device was disposed while a transfer was still abandoned. Benign
                // teardown, and this can run from a discarded continuation — never throw.
            }
        }

        // Published while this download holds the gate, so a drop from here on reaches it (#1102).
        // The fence of the exchange comes before the reads below; a drop that the device reported
        // before the publish is caught by them instead, a reconnect since by the generation.
        var connectionEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _downloadConnectionEnded, connectionEnded);
        if (!_host.IsConnected || Volatile.Read(ref _connectionGeneration) != connection)
        {
            connectionEnded.TrySetResult();
        }

        var hardDeadline = HardDeadlineFor(budget);

        // hardDeadlineCts runs on its own timer, independent of the Task.Delay race below, so
        // it still reaches the worker if the worker only returns long after the race was
        // decided. linkedCts is what the worker observes: caller cancellation OR the deadline.
        var hardDeadlineCts = new CancellationTokenSource(hardDeadline, Clock);
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, hardDeadlineCts.Token);

        // Stops the racing delay the moment the outcome is decided — without it, a download
        // that finishes in a second would leave a 30-minute timer registered behind it.
        var raceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Cancelled only on the abandon path below, never by the deadline timer or the caller
        // alone: a worker that is still unwinding on its own keeps the teardown courtesy wait.
        var abandonedCts = new CancellationTokenSource();

        // LongRunning (a dedicated thread, not a pooled one): the transfer's synchronous
        // prefix — the consumer stop-and-join, PrepareSdInterface's blocking writes — otherwise
        // runs on the CALLING thread up to the first await, which on a UI thread means a
        // wedged device freezes the window, and which would put that prefix outside the very
        // deadline it needs to be inside. A pooled Task.Run would also tie up a worker for the
        // transfer's full blocking duration. Pass CancellationToken.None to StartNew itself:
        // the worker's own token still cancels its waits, and "cancelled before start" must
        // not surface as an operation fault. (Mirrors WifiBridgeActivator, #294/#295/#326.)
        var workerTask = Task.Factory.StartNew(
            () => operation(linkedCts.Token, abandonedCts.Token),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();

        try
        {
            // The worker first: when it has already finished, its own outcome wins even if the
            // connection ended at the same moment.
            var deadlineTask = Task.Delay(hardDeadline, Clock, raceCts.Token);
            var winner = await Task.WhenAny(workerTask, deadlineTask, connectionEnded.Task, failedBeforeTheEnd)
                .ConfigureAwait(false);

            if (winner == failedBeforeTheEnd && !workerTask.IsCompleted)
            {
                winner = await Task.WhenAny(
                    workerTask,
                    deadlineTask,
                    Task.Delay(FailedDownloadGrace, Clock, raceCts.Token)).ConfigureAwait(false);
            }

            // A connection that ended gives the worker a short grace before it is given up on. A
            // transfer that already has the end-of-file marker is only confirming nothing follows
            // it, and the closing link is what answers that: given the moment, it completes with
            // the whole file instead of losing it to the drop. A read parked on the dead link
            // never returns, and the grace bounds the wait for it.
            if (winner == connectionEnded.Task && !workerTask.IsCompleted)
            {
                winner = await Task.WhenAny(
                    workerTask,
                    deadlineTask,
                    Task.Delay(ConnectionEndedGrace, Clock, raceCts.Token)).ConfigureAwait(false);
            }

            // Only abandon when the worker is genuinely still running: WhenAny can hand back
            // the delay even though the worker completed at that same boundary, and awaiting
            // it below honors that result instead of discarding it.
            if (winner != workerTask && !workerTask.IsCompleted)
            {
                // Tell the caller before unwinding: the worker keeps running and keeps the
                // transport, so any cleanup that would write to it has to be skipped.
                onWorkerAbandoned();

                // Before the caller hears of the cancellation, so that its next download sees it.
                _cancelledDownloadUnwinding = cancellationToken.IsCancellationRequested
                    && !connectionEnded.Task.IsCompleted;

                // And tell a disconnect not to wait for the operation lock this worker holds:
                // the transport close that ends its parked read comes after that wait (#1097).
                abandonedCts.Cancel();

                // Cancel explicitly instead of relying on the deadline timer having fired: the
                // delay above and hardDeadlineCts are two separate timers of the same duration,
                // so the delay can win by a hair and leave a late-returning worker running one
                // more state-changing step after the caller already threw. Idempotent. It is
                // also what stops the worker when the connection ended, which no timer reports.
                hardDeadlineCts.Cancel();

                // The worker may be parked in native serial I/O that no token can interrupt, so
                // it is ABANDONED, not awaited — waiting for it is the hang being bounded here.
                // Observe its eventual fault so it cannot resurface as an UnobservedTaskException,
                // and dispose the sources only once it is done with them (disposing early would
                // turn its pending waits into ObjectDisposedException instead of cancellation).
                _ = workerTask.ContinueWith(
                    t =>
                    {
                        _ = t.Exception;
                        linkedCts.Dispose();
                        hardDeadlineCts.Dispose();
                        abandonedCts.Dispose();

                        // Only now is the transport genuinely free for another download.
                        ReleaseGate();
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);

                // Prefer surfacing caller cancellation over a generic timeout when both raced.
                cancellationToken.ThrowIfCancellationRequested();

                if (failedBeforeTheEnd.IsCompletedSuccessfully)
                {
                    ExceptionDispatchInfo.Throw(await failedBeforeTheEnd.ConfigureAwait(false));
                }

                // A connection that ended is the truer answer than the deadline: nothing more of
                // the file could arrive, and the caller needs to reconnect either way.
                throw connectionEnded.Task.IsCompleted
                    ? SdCardTransferStalledException.ForLostConnection(fileName, bytesReceived())
                    : SdCardTransferStalledException.ForAbandonedTransfer(fileName, bytesReceived(), hardDeadline);
            }

            // Propagate success or the transfer's own exception unchanged.
            await workerTask.ConfigureAwait(false);
        }
        finally
        {
            // Before the gate can be released below, so a later download never finds this one's
            // signal. A drop reported after this is not this download's to see.
            Interlocked.CompareExchange(ref _downloadConnectionEnded, null, connectionEnded);

            raceCts.Cancel();
            raceCts.Dispose();

            // The abandon path hands disposal and the gate to its continuation instead; do it
            // here only when the worker actually finished (the common, non-hung case).
            if (workerTask.IsCompleted)
            {
                linkedCts.Dispose();
                hardDeadlineCts.Dispose();
                abandonedCts.Dispose();
                ReleaseGate();
            }
        }
    }


    /// <summary>
    /// Harmony <c>SYS_FS_ERROR</c> codes meaning "that path is not on the card":
    /// <c>SYS_FS_ERROR_NO_FILE = 4</c> and <c>SYS_FS_ERROR_NO_PATH = 5</c>. The
    /// enum runs sequentially from <c>SYS_FS_ERROR_OK = 0</c> — see the
    /// firmware's <c>config/default/system/fs/sys_fs.h</c>.
    /// </summary>
    private static readonly int[] DirectoryNotFoundFsErrors = { 4, 5 };

    /// <summary>
    /// Reads the <c>N</c> out of a <c>"[Error:N]Failed to open directory [path]"</c>
    /// line and reports whether it is a not-found code. An unparsable or
    /// unrecognised code answers false, so anything unfamiliar keeps the broader
    /// <see cref="SdCardFilesystemException"/> rather than being narrowed on a guess.
    /// </summary>
    private static bool IsDirectoryNotFound(string deviceMessage)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            deviceMessage, @"^\[Error:(\d+)\]");
        if (!match.Success)
        {
            return false;
        }

        return int.TryParse(match.Groups[1].Value, out var code)
            && System.Array.IndexOf(DirectoryNotFoundFsErrors, code) >= 0;
    }

    /// <summary>
    /// Pulls the path out of the trailing <c>[path]</c> of a firmware directory
    /// error line, or null when there is none.
    /// </summary>
    /// <remarks>
    /// Searches only AFTER the leading <c>[Error:N]</c>. Taking the last bracket
    /// pair in the whole line looks equivalent and is not: on the older phrasing
    /// <c>"[Error:5]Failed to open directory /Daqifi"</c>, which has no bracketed
    /// path at all, the last pair IS the error prefix and the path comes back as
    /// <c>"Error:5"</c>. Caught by the test that pins that phrasing.
    /// </remarks>
    private static string? ExtractBracketedPath(string deviceMessage)
    {
        var prefixEnd = deviceMessage.IndexOf(']');
        var searchFrom = prefixEnd >= 0 ? prefixEnd + 1 : 0;
        if (searchFrom >= deviceMessage.Length)
        {
            return null;
        }

        var close = deviceMessage.LastIndexOf(']');
        if (close < searchFrom)
        {
            return null;
        }

        var open = deviceMessage.LastIndexOf('[', close - 1);
        if (open < searchFrom)
        {
            return null;
        }

        var path = deviceMessage.Substring(open + 1, close - open - 1).Trim();
        return path.Length == 0 ? null : path;
    }

    /// <summary>
    /// Inspects the final response from a <c>SYSTem:STORage:SD:LISt?</c> exchange
    /// and returns the typed <see cref="SdCardOperationException"/> for a real failure the
    /// device reported (no SD card, filesystem error, generic SCPI error), or null when
    /// there is none. Returned rather than thrown so <see cref="ClassifySdListReply"/> can
    /// rank it and each caller can decide what to do with it.
    /// A reply with entries and an interleaved SCPI error still has to pass the listing
    /// status and firmware checks in <see cref="ClassifySdListReply"/>.
    /// </summary>
    private static SdCardOperationException? GetSdCardListError(IReadOnlyList<string> lines)
    {
        // LastScpiError must only carry a real SCPI-formatted error so callers
        // can rely on its shape. Firmware status text ("Error !! ...") is
        // surfaced via the exception's Message and RawDeviceResponse instead.
        var lastScpiError = ScpiResponseClassifier.GetLastScpiErrorLine(lines);

        // Specific firmware-emitted error markers take precedence over generic
        // content/error checks. They're plain text (not SCPI-shaped), so a
        // simple "is there any content line?" check would otherwise miss them
        // and pass garbage to the parser.
        if (lines.Any(l => l.IndexOf(NoSdCardMarker, StringComparison.OrdinalIgnoreCase) >= 0))
        {
            return new SdCardNotPresentException(lines, lastScpiError);
        }

        var filesystemErrorLine = lines.FirstOrDefault(l =>
            l.IndexOf(DirectoryOpenFailureMarker, StringComparison.OrdinalIgnoreCase) >= 0);
        if (filesystemErrorLine != null)
        {
            var trimmed = filesystemErrorLine.Trim();

            // "The directory is not there" is a normal state, not a fault, and
            // it is worth telling apart: a freshly formatted card has no log
            // directory until the first capture writes one, so a caller that
            // renders every filesystem error identically shows a scary message
            // for "you have not logged anything yet". Firmware #798 is what
            // makes this observable at all -- before it, listing a directory
            // that did not exist created it and reported it empty.
            if (IsDirectoryNotFound(trimmed))
            {
                return new SdCardDirectoryNotFoundException(
                    lines, lastScpiError, trimmed, ExtractBracketedPath(trimmed));
            }

            return new SdCardFilesystemException(lines, lastScpiError, trimmed);
        }

        // If any line looks like a real result (non-empty, not an error or
        // firmware status line), let the marker checks decide. Stray interleaved
        // error lines are still parsed away by SdCardFileListParser.
        //
        // The end-of-listing marker is framing, not a result. Counting it as
        // content would let a stale marker -- one left in the buffer by an
        // earlier timed-out exchange, which is exactly what
        // TrySplitAtSdListTerminator warns about -- vouch for a reply whose
        // only other line is this request's SCPI error, and the caller would
        // be handed a confidently empty card.
        if (HasListingContent(lines))
        {
            return null;
        }

        if (lastScpiError != null)
        {
            return new SdCardOperationException(
                "The SD card list operation failed: " + lastScpiError,
                lines,
                lastScpiError);
        }

        // Defensive fallback: firmware status text ("Error !! ...") with no
        // SCPI error and no recognized marker. Shouldn't happen for known
        // firmware paths, but surfacing it as a typed exception is far
        // better than silently returning an empty list.
        var nonResultLine = lines.FirstOrDefault(l =>
            !string.IsNullOrWhiteSpace(l) && ScpiResponseClassifier.IsErrorResponseLine(l))?.Trim();
        if (nonResultLine != null)
        {
            return new SdCardOperationException(
                "The SD card list operation failed: " + nonResultLine,
                lines,
                lastScpiError: null);
        }

        // No error lines and no content lines — empty directory. Caller continues.
        // Safe to treat as empty rather than as a lost reply: GetSdCardFilesAsync only reaches
        // this point once the device has answered the end-of-listing terminator (#396).
        return null;
    }

    /// <summary>
    /// The refusal in a delete exchange (<c>DELETE</c>, <c>LIST</c>, <c>SYSTem:ERRor?</c>), or
    /// null when there is none: the volunteered <c>**ERROR</c> line while the firmware still
    /// prints one, otherwise the queue's reply, which is all strict-SCPI firmware sends
    /// (issue #1145). The queue is FIFO, so its reply is the delete's own error ahead of the
    /// listing's.
    /// </summary>
    private static string? GetDeleteExchangeError(SdExchange exchange) =>
        ScpiResponseClassifier.GetLastScpiErrorLine(exchange.Lines) ?? AttributedQueueVerdict(exchange).ErrorLine;

    /// <summary>
    /// True when a listing holds a line that looks like a real result: not blank, not an error
    /// or firmware status line, not the end-of-listing marker, and not the device's echo of a
    /// command the SD exchanges send.
    /// </summary>
    private static bool HasListingContent(IReadOnlyList<string> listing) =>
        listing.Any(line =>
            !string.IsNullOrWhiteSpace(line)
            && !ScpiResponseClassifier.IsErrorResponseLine(line)
            && !SdCardFileListParser.IsListEndMarker(line, out _)
            && !IsSdCommandEcho(line));

    /// <summary>
    /// True when <paramref name="line"/> is the device echoing a command an SD listing exchange
    /// sends (<c>LIST?</c>, <c>DELete</c>, <c>SYSTem:ERRor?</c>), with or without the
    /// <c>DAQIFI&gt;</c> prompt ahead of it, or the bare prompt. A board reset turns echo back on,
    /// and an echo is not a listing entry: counted as one, it kept a no-card reply from being read
    /// as no card (issue #1145).
    /// </summary>
    private static bool IsSdCommandEcho(string line)
    {
        var text = line.Trim();
        if (text.StartsWith(EchoPromptPrefix, StringComparison.OrdinalIgnoreCase))
        {
            text = text[EchoPromptPrefix.Length..].Trim();
        }

        return text.Length == 0
            || string.Equals(text, ScpiMessageProducer.GetSdFileList.Data, StringComparison.OrdinalIgnoreCase)
            || string.Equals(text, ScpiMessageProducer.GetSystemError.Data, StringComparison.OrdinalIgnoreCase)
            || text.StartsWith(SdDeleteCommandPrefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The prompt the firmware prints ahead of a command it echoes.</summary>
    private const string EchoPromptPrefix = "DAQIFI>";

    /// <summary>The start of the <c>DELete</c> command, as <see cref="ScpiMessageProducer.DeleteSdFile"/> builds it.</summary>
    private const string SdDeleteCommandPrefix = "SYSTem:STORage:SD:DELete ";
}
