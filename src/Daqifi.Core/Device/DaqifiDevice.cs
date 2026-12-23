using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Consumers;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device.Capabilities;
using Daqifi.Core.Device.Internal;
using Daqifi.Core.Firmware;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Daqifi.Core.Internal.DiagnosticGuard;

namespace Daqifi.Core.Device;

/// <summary>
/// Represents a DAQiFi device that can be connected to and communicated with.
/// This is the base implementation of the IDevice interface.
/// </summary>
/// <remarks>
/// <para>
/// <b>Thread accounting (issue #491).</b> A connected, idle device holds exactly two dedicated
/// background threads: the <see cref="MessageProducer{T}"/> write loop and the
/// <see cref="StreamMessageConsumer{T}"/> read loop started in <c>CompleteConnect</c>. Neither
/// spins — the producer parks on a sticky wait with no polling timeout, and the consumer blocks
/// in <c>Stream.Read</c> — so a fleet of N connected devices holds 2N threads regardless of
/// traffic, not 2N busy loops.
/// </para>
/// <para>
/// A text (SCPI) exchange (<see cref="TextExchangeEngine"/>) adds none. It used to stop the read
/// loop, start a second, line-based one for the reply, and then restart the first on a fresh
/// thread — two thread creations and about 135 ms per exchange. The read loop now frames reply
/// lines itself for the duration of an exchange, so the same two threads serve the whole
/// connection (issue #900). Only a raw capture (an SD download) still stops the read loop, and
/// it restarts it on a fresh thread afterwards.
/// </para>
/// </remarks>
public class DaqifiDevice : IDevice, IDisposable, IAsyncDisposable, ITextExchangeHost, IOperationSerializationHost, IReconnectHost, ISerialPortNamed, IErrorQueueReader
{
    /// <summary>
    /// Gets the name of the device.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets a value indicating whether the device is currently connected.
    /// </summary>
    public bool IsConnected => _state.IsConnected();

    /// <summary>
    /// Throws <see cref="DeviceNotConnectedException"/> when this device is not connected.
    /// </summary>
    /// <remarks>
    /// The device-side face of <see cref="ConnectionGuard"/>: the operation collaborators run
    /// the same guard through their host seam (<c>_host.EnsureConnected()</c>), while the few
    /// guards that live on the device itself go through here. Declared as an instance method
    /// rather than another <see cref="ConnectionGuard"/> extension so that a call inside this
    /// class or <see cref="DaqifiStreamingDevice"/> — which also implements the host interfaces
    /// — binds here unambiguously.
    /// </remarks>
    /// <exception cref="DeviceNotConnectedException">The device is not connected.</exception>
    internal void EnsureConnected() => ConnectionGuard.EnsureConnected(IsConnected);

    /// <summary>
    /// Throws <see cref="DeviceNotConnectedException"/> when this device is not connected, then
    /// throws if <paramref name="cancellationToken"/> has already been cancelled.
    /// </summary>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <exception cref="DeviceNotConnectedException">The device is not connected.</exception>
    internal void EnsureConnected(CancellationToken cancellationToken)
        => ConnectionGuard.EnsureConnected(IsConnected, cancellationToken);

    /// <summary>
    /// Starts the device's reader again when a raw capture left it stopped, so that a command
    /// whose answer arrives as stream frames is not sent to a device that nothing reads
    /// (issue #975).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A no-op on a running reader, which is every reader except one that a raw capture could
    /// not restart because its stream was stuck. It is also a no-op on a device without a reader,
    /// and while a raw capture is running: that capture stopped the reader on purpose, and its
    /// own restart runs before the send this guards is replayed.
    /// </para>
    /// <para>
    /// A text exchange asks the same question of the reader before it relies on it
    /// (<see cref="ITextExchangeHost.BeginTextCaptureAsync"/>). A stream start is not a text
    /// exchange, so before this it sent the start command to a stopped reader and reported a
    /// running session that never delivered a frame.
    /// </para>
    /// </remarks>
    /// <param name="operation">The name of the operation that needs the reader, for the exception message.</param>
    /// <exception cref="ConsumerThreadNotExitedException">The reader is stopped, and it cannot start because its previous thread has not exited.</exception>
    /// <exception cref="DeviceNotConnectedException">A teardown disposed the reader.</exception>
    internal void EnsureMessageReaderRunning(string operation)
    {
        if (_isInsideTextExchange.Value || _operations.IsOperationInFlightElsewhere)
        {
            return;
        }

        StartStoppedReader(operation);
    }

    /// <summary>
    /// Whether the reader runs, started now if it has to be, for a held-back command whose answer
    /// only the reader can deliver and whose turn has come (issue #975).
    /// </summary>
    /// <remarks>
    /// <see cref="EnsureMessageReaderRunning"/> cannot answer for a command that is held back: a raw
    /// capture on another flow has stopped the reader on purpose, and whether its restart works is
    /// known only when the capture ends. The command is replayed right after that restart. Usually
    /// the throttle on <c>ErrorOccurred</c> folds the raise here into the capture's own report of the
    /// same stuck reader, a moment earlier.
    /// </remarks>
    /// <param name="operation">The name of the operation, for the refusal's message.</param>
    /// <param name="onNotSent">Receives the refusal, before it is logged and raised on <c>ErrorOccurred</c>, when the reader cannot start.</param>
    internal bool ReaderRunsForHeldBackSend(string operation, Action<Exception> onNotSent)
    {
        try
        {
            StartStoppedReader(operation);
            return true;
        }
        catch (ConsumerThreadNotExitedException ex)
        {
            onNotSent(ex);
            SafeLog(() => _logger.LogWarning(
                ex,
                "{Operation} was parked behind a raw capture and was not sent: the reader could not start again.",
                operation));
            RaiseDeviceError(DeviceErrorSource.MessageConsumer, ex);
            return false;
        }
    }

    /// <summary>
    /// Starts the reader when it is stopped. A no-op on a running reader and on a device without
    /// one. The shared body of <see cref="EnsureMessageReaderRunning"/> and the parked-send check.
    /// </summary>
    private void StartStoppedReader(string operation)
    {
        // Snapshotted once: a teardown nulls the field.
        var consumer = _messageConsumer;
        if (consumer == null || consumer.IsRunning)
        {
            return;
        }

        try
        {
            consumer.Start();
        }
        catch (ObjectDisposedException ex)
        {
            throw new DeviceNotConnectedException(
                $"{operation} cannot run because the device's connection was torn down.",
                ex,
                isShuttingDown: true);
        }
        catch (ConsumerThreadNotExitedException ex)
        {
            throw new ConsumerThreadNotExitedException(
                $"{operation} cannot run because the device's message reader is stopped and its "
                + "previous thread has not exited. The device stream appears stuck. Nothing would "
                + "read the device's answer, so the command was not sent. Reconnect the device.",
                ex);
        }
    }

    /// <summary>
    /// Gets a snapshot of the device metadata: part number, firmware version, capabilities, etc.
    /// </summary>
    /// <remarks>
    /// The snapshot never changes. Each status message replaces it whole, so a reader on another
    /// thread sees all of a message or none of it. Read this property again for the latest
    /// snapshot, and read it once when several values have to agree.
    /// </remarks>
    public DeviceMetadata Metadata => Volatile.Read(ref _metadata);

    private DeviceMetadata _metadata = new();

    /// <summary>
    /// Replaces <see cref="Metadata"/> with what <paramref name="change"/> makes of it, without
    /// losing an update made by another thread at the same time.
    /// </summary>
    /// <remarks>
    /// For Core, and for a subclass that stands in for a device (a simulator or a test double).
    /// The device's own status messages go through <see cref="OnStatusMessageReceived"/>.
    /// A change that sets <see cref="DeviceMetadata.DeviceType"/> must set
    /// <see cref="DeviceMetadata.Capabilities"/> with it: a status message derives them only when it
    /// reports a different board.
    /// </remarks>
    /// <param name="change">
    /// Returns the new snapshot. It runs again if another thread replaced the metadata meanwhile,
    /// so it must have no side effects.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="change"/> is <c>null</c>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="change"/> returned <c>null</c>.</exception>
    protected internal void UpdateMetadata(Func<DeviceMetadata, DeviceMetadata> change)
    {
        ArgumentNullException.ThrowIfNull(change);

        ImmutableInterlocked.Update(
            ref _metadata,
            static (current, change) => change(current)
                ?? throw new InvalidOperationException("The metadata change returned null."),
            change);
    }

    /// <summary>
    /// Minimum firmware version daqifi-core is built and tested against (ADR 0001,
    /// docs/adr/0001-firmware-feature-gating.md). Every SCPI command daqifi-core issues today
    /// exists on all firmware at or above this floor, so a device below it gets best-effort
    /// behavior: an individual command may still work, but any that don't are surfaced as a
    /// typed <see cref="FeatureNotSupportedException"/> via the wire-level <c>-113</c>
    /// "Undefined header" backstop, rather than a guarantee up front.
    /// </summary>
    public static readonly FirmwareVersion MinimumSupportedFirmware = new(3, 5, 0, 0, null, 0);

    /// <summary>
    /// Gets a value indicating whether the connected device's reported firmware version meets
    /// <see cref="MinimumSupportedFirmware"/>. Evaluated live against <see cref="Metadata"/> on every
    /// access — not cached — so it always reflects the most recently reported version rather than
    /// a stale snapshot. Returns <c>false</c> if the firmware version has not yet been reported or
    /// does not parse; callers should treat that as "unknown", not "confirmed unsupported".
    /// </summary>
    public bool IsFirmwareVersionSupported =>
        FirmwareVersion.TryParse(Metadata.FirmwareVersion, out var parsed) && parsed >= MinimumSupportedFirmware;

    /// <summary>
    /// Gets a value indicating whether this device supports <paramref name="feature"/>, per the
    /// requirement table behind ADR 0001 (docs/adr/0001-firmware-feature-gating.md). Consumers
    /// branch on this instead of comparing firmware version strings themselves.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Evaluated against the current <see cref="Metadata"/> on every call — never cached —
    /// because the board variant and the firmware version arrive in separate status-message
    /// branches, so any precomputed flag would be snapshotted before one of them and go stale.
    /// </para>
    /// <para>
    /// The two axes fail differently, deliberately:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <b>Firmware version fails closed.</b> A version that is absent or does not parse yields
    /// <c>false</c> for any version-gated feature. Dispatching a command the firmware may not
    /// implement is the more expensive mistake (over WiFi, an SD command on pre-v3.7.0 firmware
    /// stalls on the shared SPI bus), so an unknown version is not treated as permission.
    /// </description></item>
    /// <item><description>
    /// <b>Board and hardware requirements are evaluated only once the board is known.</b> While
    /// <see cref="DeviceMetadata.DeviceType"/> is <see cref="DeviceType.Unknown"/>,
    /// <see cref="DeviceCapabilities.FromDeviceType"/> has not run and
    /// <see cref="DeviceMetadata.Capabilities"/> holds all-<c>false</c> defaults that mean "not
    /// yet known", not "hardware absent" — so those requirements are skipped rather than read
    /// as violated, which would otherwise refuse features on a device that simply has not
    /// reported its part number yet. The firmware's wire-level <c>-113</c> reply remains the
    /// authoritative backstop for that window.
    /// </description></item>
    /// </list>
    /// </remarks>
    /// <param name="feature">The feature to test.</param>
    /// <returns><c>true</c> if the device meets every requirement for <paramref name="feature"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="feature"/> has no entry in the requirement table.
    /// </exception>
    public bool Supports(DeviceFeature feature) =>
        EvaluateSupport(feature) == SupportFailure.None;

    /// <summary>
    /// Which requirement axis a device failed for a feature. Determines what the typed
    /// exception is allowed to claim: only a <see cref="FirmwareVersion"/> failure may report a
    /// required firmware version, since attributing a board or hardware shortfall to the
    /// firmware would tell the caller to perform an upgrade that cannot fix it.
    /// </summary>
    private enum SupportFailure
    {
        /// <summary>Every requirement is met.</summary>
        None,

        /// <summary>The reported firmware is absent, unparseable, or older than the minimum.</summary>
        FirmwareVersion,

        /// <summary>The board variant is not on the feature's allow-list.</summary>
        Board,

        /// <summary>The device lacks hardware the feature drives.</summary>
        Hardware
    }

    /// <summary>
    /// Evaluates every requirement for <paramref name="feature"/> against the current
    /// <see cref="Metadata"/> and reports the first axis that failed. The single evaluation
    /// path behind both <see cref="Supports"/> and <see cref="EnsureSupported"/>, so the two
    /// can never disagree about whether — or why — a feature is unavailable.
    /// </summary>
    private SupportFailure EvaluateSupport(DeviceFeature feature)
    {
        var requirement = DeviceFeatureRequirements.For(feature);

        // Read once, so the board and its capabilities come from the same status message.
        var metadata = Metadata;

        if (requirement.MinVersion.HasValue
            && (!FirmwareVersion.TryParse(metadata.FirmwareVersion, out var firmware)
                || firmware < requirement.MinVersion.Value))
        {
            return SupportFailure.FirmwareVersion;
        }

        var board = metadata.DeviceType;
        if (board == DeviceType.Unknown)
        {
            return SupportFailure.None;
        }

        if (requirement.Boards.HasValue && !requirement.Boards.Value.Contains(board))
        {
            return SupportFailure.Board;
        }

        var capabilities = metadata.Capabilities;
        if (requirement.Hardware.HasFlag(HardwareRequirement.SdCard) && !capabilities.HasSdCard)
        {
            return SupportFailure.Hardware;
        }

        if (requirement.Hardware.HasFlag(HardwareRequirement.Wifi) && !capabilities.HasWifi)
        {
            return SupportFailure.Hardware;
        }

        return SupportFailure.None;
    }

    /// <summary>
    /// Throws a typed <see cref="FeatureNotSupportedException"/> unless this device supports
    /// <paramref name="feature"/>. The up-front counterpart to the firmware's wire-level
    /// <c>-113</c> "Undefined header" backstop: it pre-empts the round-trip for a feature the
    /// device is known to lack.
    /// </summary>
    /// <param name="feature">The feature the caller is about to use.</param>
    /// <exception cref="FeatureNotSupportedException">
    /// Thrown when <see cref="Supports"/> returns <c>false</c> for <paramref name="feature"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="feature"/> has no entry in the requirement table.
    /// </exception>
    public void EnsureSupported(DeviceFeature feature)
    {
        var failure = EvaluateSupport(feature);
        if (failure == SupportFailure.None)
        {
            return;
        }

        // Report a required firmware version only when the version is what failed. A board or
        // hardware shortfall on a device whose firmware already meets the minimum would
        // otherwise produce a self-contradictory "Requires firmware >= 3.7.0; the device
        // reports '3.7.0'" — pointing the caller at an upgrade that cannot help.
        throw BuildFeatureNotSupportedException(
            feature,
            failure == SupportFailure.FirmwareVersion
                ? DeviceFeatureRequirements.For(feature).MinVersion
                : null);
    }

    /// <summary>
    /// Builds the typed <see cref="FeatureNotSupportedException"/> for a feature the firmware
    /// rejected on the wire, attributing the failure to the firmware version.
    /// </summary>
    /// <remarks>
    /// For the <c>-113</c> "Undefined header" backstop, where the device itself is the
    /// authority: the firmware does not recognize the command at all, so the required version
    /// from the table is the actionable answer and no table re-evaluation is wanted. Up-front
    /// checks go through <see cref="EnsureSupported"/> instead, which reports a required
    /// version only when the version is the axis that actually failed.
    /// </remarks>
    /// <param name="feature">The feature the device does not support.</param>
    /// <param name="rawDeviceResponse">The reply the device rejected the command with.</param>
    /// <returns>The exception to throw.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="feature"/> has no entry in the requirement table.
    /// </exception>
    private protected FeatureNotSupportedException CreateFeatureNotSupportedException(
        DeviceFeature feature,
        IReadOnlyList<string> rawDeviceResponse) =>
        BuildFeatureNotSupportedException(
            feature,
            DeviceFeatureRequirements.For(feature).MinVersion,
            rawDeviceResponse);

    /// <summary>
    /// Assembles a <see cref="FeatureNotSupportedException"/> from the current
    /// <see cref="Metadata"/>, with the required version supplied by the caller so each entry
    /// point controls whether a firmware version is claimed as the cause.
    /// </summary>
    private FeatureNotSupportedException BuildFeatureNotSupportedException(
        DeviceFeature feature,
        FirmwareVersion? requiredVersion,
        IReadOnlyList<string>? rawDeviceResponse = null)
    {
        var metadata = Metadata;
        return new FeatureNotSupportedException(
            feature,
            requiredVersion,
            metadata.FirmwareVersion,
            metadata.DeviceType == DeviceType.Unknown ? null : metadata.DeviceType,
            rawDeviceResponse);
    }

    /// <summary>
    /// Gets the collection of channels populated from device status messages.
    /// </summary>
    /// <remarks>
    /// This collection is populated when <see cref="PopulateChannelsFromStatus"/> is called
    /// with a valid protobuf status message from the device.
    /// </remarks>
    public IReadOnlyList<IChannel> Channels => _channels.AsReadOnly();

    /// <summary>
    /// Returns a point-in-time snapshot of the channel collection, taken under the
    /// channels lock so it is safe to enumerate even when a status message repopulates
    /// the collection concurrently on the consumer thread.
    /// </summary>
    /// <remarks>
    /// The public <see cref="Channels"/> property exposes a live view over the backing list;
    /// callers that fold over channels off the consumer thread (e.g. the device-level
    /// channel-management API, or an out-of-process control surface) should use this snapshot
    /// instead to avoid a concurrent-mutation <see cref="InvalidOperationException"/> or a torn read.
    /// </remarks>
    /// <returns>A lock-protected copy of the current channel collection.</returns>
    public IReadOnlyList<IChannel> GetChannelsSnapshot()
    {
        lock (_channelsLock)
        {
            return _channels.ToArray();
        }
    }

    /// <inheritdoc cref="GetChannelsSnapshot"/>
    private protected IReadOnlyList<IChannel> SnapshotChannels() => GetChannelsSnapshot();

    /// <summary>
    /// A counter that changes whenever this device's set of channels, or any of their enabled
    /// states, changes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Lets a caller that would otherwise re-derive something from <see cref="Channels"/> on
    /// every frame cache that derivation instead and rebuild it only when this value moves. The
    /// streaming decoder does exactly that with the sorted set of active analog channels, which
    /// it used to snapshot, filter and sort a thousand times a second for a set that changes
    /// when someone configures the device (issue #490).
    /// </para>
    /// <para>
    /// It is a change token, not a count: only inequality with a previously observed value is
    /// meaningful. Read it <em>before</em> taking the snapshot you intend to cache — a change
    /// landing in between then makes the cached value merely stale-by-one-frame rather than
    /// stale forever.
    /// </para>
    /// </remarks>
    internal long ChannelStateVersion => Interlocked.Read(ref _channelStateVersion);

    /// <summary>
    /// Bumps <see cref="ChannelStateVersion"/>. Subscribed to every channel this device owns,
    /// so that every change of <see cref="IChannel.IsEnabled"/> invalidates the same caches that
    /// <see cref="PopulateChannelsFromStatus"/> does.
    /// </summary>
    private void OnChannelEnablementChanged() => Interlocked.Increment(ref _channelStateVersion);

    /// <summary>
    /// Whether <paramref name="updated"/> holds a different set of channel instances, in a
    /// different order, from <paramref name="current"/>.
    /// </summary>
    /// <remarks>
    /// Instance identity, not <c>(type, number)</c> identity. Two channels can carry the same
    /// number and type and still be different objects — the populator builds a new one whenever
    /// it cannot reuse the old — and anything caching the old instance would keep writing
    /// samples into a channel the device has replaced.
    /// </remarks>
    private static bool MembershipChanged(List<IChannel> current, List<IChannel> updated)
    {
        if (current.Count != updated.Count)
        {
            return true;
        }

        for (var i = 0; i < current.Count; i++)
        {
            if (!ReferenceEquals(current[i], updated[i]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Runs <paramref name="action"/> under the same lock that guards structural access to
    /// <see cref="_channels"/> and the status-driven <c>IsEnabled</c> resync in
    /// <see cref="PopulateChannelsFromStatus"/>. A subclass's channel-management API (e.g.
    /// enable/disable) should mutate <see cref="IChannel.IsEnabled"/> and compute any derived
    /// outbound state (an ADC/DIO enable mask) inside this critical section, so a concurrent
    /// status frame on the consumer thread cannot interleave between the mutation and the
    /// read that derives the mask — which would send a mask computed from a value the status
    /// frame is about to overwrite (#409). Callers must perform blocking I/O (e.g. <c>Send</c>)
    /// outside this method; the lock is reentrant, so calling <see cref="SnapshotChannels"/>
    /// from within <paramref name="action"/> is safe.
    /// </summary>
    private protected T WithChannelsLock<T>(Func<T> action)
    {
        lock (_channelsLock)
        {
            return action();
        }
    }

    /// <inheritdoc cref="WithChannelsLock{T}"/>
    private protected void WithChannelsLock(Action action)
    {
        lock (_channelsLock)
        {
            action();
        }
    }

    /// <summary>
    /// Gets the device's timestamp clock frequency in Hz.
    /// Populated from the <c>TimestampFreq</c> field of the status message.
    /// Used as the fallback frequency for SD card log file parsing when no
    /// per-message timestamp frequency is available.
    /// </summary>
    public uint TimestampFrequencyHz { get; private set; }

    /// <summary>
    /// Gets where the device is in its life.
    /// </summary>
    public DeviceState State => _state;

    /// <summary>
    /// When <c>true</c>, <see cref="InitializeAsync"/> omits the initialization commands that
    /// would halt or re-route a stream the device is already running, so connecting does not
    /// disturb a session started elsewhere. Default is <c>false</c> — the historical behavior,
    /// where connecting takes control of the device.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Streaming is a single global device state: one acquisition at one rate, delivered to one
    /// interface. The default initialization sequence stops that stream, sets the device's power
    /// state, fixes the stream format, and (over USB) routes the stream to this connection. That
    /// is correct when this session owns the device — it also clears a stream orphaned by a
    /// previously crashed session — but a <em>second</em> session running it silently ends the
    /// first session's acquisition, with no error surfaced to either side.
    /// </para>
    /// <para>
    /// With this set, initialization sends only <c>SYSTem:ECHO -1</c> (so replies to this
    /// connection can be parsed) followed by the read-only identity and capability queries.
    /// Skipped are <c>SYSTem:StopStreamData</c>, <c>SYSTem:POWer:STATe 1</c>,
    /// <c>SYSTem:STReam:FORmat 0</c>, and the USB <c>SYSTem:STReam:INTerface</c> routing step.
    /// </para>
    /// <para>
    /// The resulting session is fully usable for status, metadata, channel inspection, and any
    /// command the caller chooses to send. It is <em>not</em> configured to stream: the device's
    /// stream format and destination interface are left exactly as the other session left them,
    /// and stream frames continue to go wherever they were already going. A session that later
    /// wants to stream itself must take control of the device, which necessarily stops whatever
    /// the other session was doing.
    /// </para>
    /// <para>
    /// Read once, when <see cref="InitializeAsync"/> runs; changing it afterwards has no effect.
    /// This guards only against this library's own connect sequence — it is not device-side
    /// arbitration, and two processes can still fight over one unit. Within a single process,
    /// prefer <see cref="DaqifiDeviceRegistry"/>, which refuses to open the same physical unit
    /// twice.
    /// </para>
    /// </remarks>
    public bool PreserveActiveStream { get; set; }

    // Snapshot the factory option for the lifetime of this device, including deferred
    // initialization and any later sessions opened on it.
    internal ulong? ExpectedSerialNumber { get; init; }

    /// <summary>
    /// Where this device is in its life. Written only by <see cref="TryCommitTransition"/>,
    /// <see cref="TryBeginInitialization"/> and <see cref="HandleConnectionLost"/>, under
    /// <see cref="_lifecycleTransitionLock"/>, each time with a place in <see cref="_stateChanges"/>.
    /// </summary>
    private volatile DeviceState _state = DeviceState.Disconnected;

    /// <summary>Makes checking a lifecycle change against the table and writing it one step.</summary>
    private readonly Lock _lifecycleTransitionLock = new();

    /// <summary>Delivers <see cref="StateChanged"/> in the order the changes were made.</summary>
    private readonly StateChangeQueue _stateChanges;

    /// <summary>
    /// Counts the lifecycle changes this device has made. Written with <see cref="_state"/>,
    /// under <see cref="_lifecycleTransitionLock"/>.
    /// </summary>
    /// <remarks>
    /// The value an initialization entered <see cref="DeviceState.Initializing"/> on is its
    /// ticket (issue #943). Any later change — a cancel, a drop, a reconnect — moves the count
    /// on, so a ticket that still equals it proves the device is in the very
    /// <c>Initializing</c> that call began, and not one a later call or a later connection owns.
    /// </remarks>
    private long _lifecycleVersion;

    /// <summary>
    /// The ticket of the initialization that last entered <see cref="DeviceState.Initializing"/>,
    /// and the task a second caller waits on for its result. Both guarded by
    /// <see cref="_lifecycleTransitionLock"/>. They describe a running initialization only while
    /// the ticket equals <see cref="_lifecycleVersion"/>.
    /// </summary>
    private long _initializationTicket;

    /// <inheritdoc cref="_initializationTicket"/>
    private TaskCompletionSource? _initializationCompletion;

    /// <summary>
    /// Sink for this device's diagnostics. Defaults to <see cref="NullLogger.Instance"/> when the
    /// caller opts out — the safety-relevant warnings (bad calibration/resolution → wrong scaled
    /// samples) are then simply discarded, as they were effectively invisible via the previous
    /// <c>Trace.WriteLine</c> path to consumers on Microsoft.Extensions.Logging. Never null.
    /// </summary>
    private readonly ILogger _logger;

    private IMessageProducer<string>? _messageProducer;

    /// <summary>
    /// The transport stream the pumps were built over, so a connect can tell that the transport has
    /// opened another one since. <c>null</c> when this device built no pumps.
    /// </summary>
    private Stream? _pumpStream;

    /// <summary>
    /// Which of the transport's connections the session is on, as
    /// <see cref="TransportStatusEventArgs.Connection"/> names it, or <c>null</c> when the transport
    /// does not say. Set before the session goes live.
    /// </summary>
    private object? _connection;

    /// <summary>
    /// The newest session epoch whose call is no longer waiting, which a drop of the live session is
    /// handled on. Behind the supervisor's own while a caller waits to disconnect or connect. Under
    /// <see cref="_lifecycleTransitionLock"/>.
    /// </summary>
    private int _settledEpoch;

    /// <summary>
    /// Set once the transport was found closed with its loss not handled yet, which shows that its
    /// <see cref="IStreamTransport.IsConnected"/> does not wait for the report. Until then a report
    /// is believed whatever that property says.
    /// </summary>
    private volatile bool _transportClosesBeforeReporting;

    /// <summary>
    /// The device's one reader: frames protobuf, and — while a text exchange holds it — reply
    /// lines, through <see cref="_wireParser"/> (issue #900). Built with the parser in
    /// <see cref="CompleteConnect"/> and dropped with it in <see cref="StopMessagePumps"/>.
    /// </summary>
    private IMessageConsumer<WireMessage>? _messageConsumer;

    /// <summary>
    /// The parser behind <see cref="_messageConsumer"/>, kept so a text exchange can switch its
    /// framing. <c>null</c> whenever the consumer is, and on a consumer this device did not build.
    /// </summary>
    private DeviceWireParser? _wireParser;
    private readonly IStreamTransport? _transport;
    // Set only by the Stream-based constructor, so Send<T> can write non-string
    // payloads directly when there's no IStreamTransport to fall back to.
    private readonly Stream? _directStream;

    /// <summary>
    /// Gets the transport used for device communication, if available.
    /// </summary>
    protected IStreamTransport? Transport => _transport;

    private ProtobufProtocolHandler? _protocolHandler;

    // Disposal gate, 0 until a caller claims teardown. Interlocked rather than a bool because
    // Dispose() and DisposeAsync() are documented as interchangeable and DisposeAsync spends
    // real awaited time inside the window a plain flag would leave open. See TryClaimDisposal.
    //
    // Not part of _state, and neither is _callerWantsDisconnected: neither is a state the
    // device is in. This one says who runs the disposal, which then still has to walk the device
    // through its ordinary disconnect. DeviceState.Disposed marks that teardown as finished.
    private int _disposeClaimed;
    private readonly List<IChannel> _channels = new();

    // Guards structural access to _channels: the consumer thread repopulates it
    // (Clear/Add in PopulateChannelsFromStatus) while caller threads fold over a
    // snapshot via SnapshotChannels for the device-level channel-management API.
    private readonly Lock _channelsLock = new();

    // Backing counter for ChannelStateVersion. Interlocked because it is bumped from whichever
    // thread changed a channel and read from the message-consumer thread.
    private long _channelStateVersion;

    // Translates a status frame's channel description into channel instances. Stateless, so
    // it is built once per device and reused for every population.
    private readonly StatusChannelPopulator _channelPopulator;

    /// <summary>
    /// Default time <see cref="InitializeAsync"/> waits for the device to report its
    /// channel configuration (via the <see cref="ChannelsPopulated"/> event) before
    /// failing with a <see cref="TimeoutException"/>.
    /// </summary>
    private static readonly TimeSpan DefaultChannelPopulationTimeout = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Set while <see cref="WaitForChannelsPopulatedAsync"/> is in flight, so that wait sees each
    /// status message and the channels it populated without subscribing to a public event, where
    /// its outcome would depend on the application's handlers (issue #1247).
    /// </summary>
    /// <remarks>
    /// Only one such wait runs at a time on a connection -- a second concurrent
    /// <see cref="InitializeAsync"/> on the same instance waits for the first and takes its
    /// result, see <see cref="TryBeginInitialization"/> -- so a single field is enough. A wait
    /// left over from a connection that has since been replaced clears the field only if it
    /// still holds its own callbacks.
    /// </remarks>
    private ChannelPopulationWait? _channelPopulationWait;

    /// <summary>
    /// The callbacks of one <see cref="WaitForChannelsPopulatedAsync"/>. One object, so they are
    /// installed and removed together.
    /// </summary>
    /// <param name="OnStatus">
    /// Receives a status message before it is applied, on the consumer thread that applies it.
    /// </param>
    /// <param name="OnPopulated">
    /// Receives the analog and digital channel counts of that status, later in the same call.
    /// </param>
    private sealed record ChannelPopulationWait(
        Action<DaqifiOutMessage> OnStatus,
        Action<int, int> OnPopulated);

    /// <summary>
    /// Interval at which <see cref="InitializeAsync"/> re-sends <c>GetDeviceInfo</c> while
    /// waiting for the first status message. Serial/CDC devices can miss the initial
    /// request while the port is still settling, so the request is repeated until
    /// channels populate or the timeout elapses.
    /// </summary>
    private static readonly TimeSpan ChannelPopulationPollInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Default wait for <see cref="RefreshDeviceStatusAsync"/>. A device that is answering at
    /// all replies in milliseconds; this is a hang detector, not a prediction.
    /// </summary>
    private static readonly TimeSpan DefaultStatusRefreshTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Serializes <see cref="RefreshDeviceStatusAsync"/>. Two concurrent refreshes would both
    /// subscribe to the same multicast <see cref="StatusMessageReceived"/> event, and a single
    /// incoming frame -- which answers only one of the two requests -- would complete both, so
    /// the loser would return a success not tied to its own request.
    /// </summary>
    private readonly SemaphoreSlim _statusRefreshGate = new(1, 1);

    /// <summary>
    /// The waiter for an in-flight <see cref="RefreshDeviceStatusAsync"/>, invoked directly
    /// rather than through the public <see cref="StatusMessageReceived"/> event.
    /// </summary>
    /// <remarks>
    /// The status it asked for has been applied by then, so no consumer subscribed to that event
    /// may delay the refresh or make it time out.
    /// Only one refresh runs at a time (<see cref="_statusRefreshGate"/>), so a single field
    /// is enough.
    /// </remarks>
    private Action<DaqifiOutMessage>? _statusRefreshWaiter;

    /// <summary>
    /// Delay in milliseconds between the stream-state commands of the <see cref="InitializeAsync"/>
    /// SCPI setup sequence, giving the firmware time to act on each one before the next arrives.
    /// </summary>
    private const int InitScpiSettleDelayMs = 100;

    /// <summary>
    /// How long the input has to stay free of protobuf frames after <see cref="InitializeAsync"/>
    /// stops the stream before it reads the error queue (issue #1096).
    /// </summary>
    /// <remarks>
    /// A board that kept streaming after its last session ended sends frames until the stop takes
    /// effect and the frames already in flight have arrived. A text exchange that opens before then
    /// sees the frames as one long reply: they keep restarting its inactivity window, so it runs
    /// to its 5 s ceiling, and the error-queue reply it asked for is lost among them. On the bench
    /// Nq1 that was 5.1 s of a 6.6 s connect, every time. At 100 Hz a frame arrives every 10 ms,
    /// so 100 ms without one means the stream has stopped. On an idle board this is the whole
    /// cost, and it replaces the settle delay the stop had inside the setup block, so an idle
    /// connect takes no longer than before.
    /// </remarks>
    private static readonly TimeSpan StreamStopQuietWindow = TimeSpan.FromMilliseconds(InitScpiSettleDelayMs);

    /// <summary>
    /// Upper bound on the wait for <see cref="StreamStopQuietWindow"/>. A device that keeps
    /// sending frames after the stop costs the connect this much and no more, and the connect
    /// then carries on as it did before issue #1096.
    /// </summary>
    private static readonly TimeSpan StreamStopQuietMaximumWait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How often <see cref="WaitForStreamToStopAsync"/> looks again, once
    /// <see cref="StreamStopQuietWindow"/> has passed, for the reader to come back from a read
    /// with nothing (issue #1141). The serial and TCP transports time a read out after 50 ms, so
    /// on an idle line that takes up to about 100 ms.
    /// </summary>
    private static readonly TimeSpan StreamStopReaderPollInterval = TimeSpan.FromMilliseconds(5);

    /// <summary>
    /// Timestamp on <see cref="_timeProvider"/> of the last protobuf frame that arrived while no
    /// protocol handler was installed. <see cref="WaitForStreamToStopAsync"/> reads it to tell
    /// whether the board is still sending.
    /// </summary>
    /// <remarks>
    /// Written only while there is no handler, which is the window between a connect and its
    /// <see cref="InitializeAsync"/>. A stream this session runs has a handler, so its frames
    /// never pay for the timestamp.
    /// </remarks>
    private long _lastUnhandledFrameTimestamp;

    /// <summary>
    /// Inactivity window in milliseconds the <see cref="InitializeAsync"/> SCPI setup exchange
    /// allows after a line arrives, before it treats the device as having finished.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Stated explicitly rather than defaulted because this is the knob the whole saving in
    /// issue #667 item 2 comes out of. The exchange ends one inactivity window after the last
    /// line, so once the terminator query has been answered this is pure waiting: the shorter
    /// it is, the sooner initialization finishes.
    /// </para>
    /// <para>
    /// The other two users of the same <c>SYSTem:ERRor?</c> terminator — the SD directory
    /// listing and the confirming-administration exchange — both raise their window to 1000ms,
    /// and this deliberately does not follow them. What they are protecting against is a
    /// verdict that trails an echo by more than the window: there, losing it means reporting an
    /// incomplete listing or failing a command the device actually accepted. Here it means
    /// only that the queue is not consulted, which is exactly where initialization stood before
    /// the terminator was added at all — the volunteered <c>**ERROR:</c> form is still read from
    /// the same response either way. The downside is therefore a lost improvement rather than a
    /// new failure, which buys a shorter window than they can take.
    /// </para>
    /// <para>
    /// 500ms rather than the 250ms default for headroom: on a device that echoes, the echo of
    /// the terminator command itself resets this clock immediately before the reply lands, and
    /// the bench Nyquist answers about 6ms after the write — so the realistic gap is tens of
    /// milliseconds and this leaves an order of magnitude over it, on a link slower than the
    /// USB CDC the figure was measured on. Bench-measured cost of the extra headroom over
    /// 250ms is about 250ms of the saving; see the PR for the A/B.
    /// </para>
    /// </remarks>
    private static readonly TimeSpan InitScpiCompletionTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Owns THE device operation lock and the backlog of sends parked behind it. Every text
    /// exchange, every <see cref="RunExclusiveAsync{TResult}"/> block, every deferred
    /// <see cref="Send{T}"/> and both teardown paths coordinate through this one collaborator
    /// (issues #186, #342; extracted by #480).
    /// </summary>
    private readonly OperationSerializer _operations;

    // Async-context flag that tracks whether the current logical flow
    // is inside ExecuteTextCommandAsync or ExecuteRawCaptureAsync; the first switches the
    // reader's framing and the second stops the reader. AsyncLocal flows across await
    // resumptions on different threads, so a setupAction that re-enters
    // ExecuteTextCommandAsync after a ConfigureAwait(false) hop is still
    // detected and surfaced as InvalidOperationException — instead of
    // reframing the reader underneath the outer exchange. Plain
    // Environment.CurrentManagedThreadId capture wouldn't work — the
    // value seen before await may not match the value seen after.
    //
    // Distinct from OperationSerializer's ownership generation: this one says "a text exchange
    // or raw capture is in progress on this flow" (nesting is a bug), that one says "this flow
    // holds the lock" (nesting is fine).
    private readonly AsyncLocal<bool> _isInsideTextExchange = new();

    /// <summary>
    /// How long <see cref="Disconnect"/> / <see cref="DisconnectAsync"/> wait to acquire the
    /// operation lock before tearing down anyway. See the remarks on
    /// <see cref="Disconnect"/> for how the budget is derived.
    /// </summary>
    private static readonly TimeSpan TextExchangeTeardownWait = TimeSpan.FromSeconds(10);


    /// <summary>
    /// Moves the device to <paramref name="next"/> if <see cref="DeviceLifecycleTable"/> permits it,
    /// then tells consumers about the change.
    /// </summary>
    /// <returns>
    /// <c>true</c> if the device is now on <paramref name="next"/>, which includes already being
    /// there; <c>false</c> if the table refused the change and the device stayed where it was.
    /// </returns>
    internal bool TryTransition(DeviceState next)
    {
        if (!TryCommitTransition(next, out var change))
        {
            return false;
        }

        Announce(change);
        return true;
    }

    /// <summary>
    /// The first half of <see cref="TryTransition"/>: writes the value and raises nothing, for a
    /// caller with more of its own state to settle before a handler can run. A handler is free to
    /// connect or disconnect from inside the event, so anything written after raising it would land
    /// on top of whatever that handler did (issue #931).
    /// </summary>
    /// <param name="next">The value to move to.</param>
    /// <param name="change">
    /// What to <see cref="Announce"/>, when this returns <c>true</c>; <c>null</c> if the device was
    /// already there. It holds back every later event until it is announced.
    /// </param>
    /// <param name="ticket">
    /// When given, the change is a report from the initialization holding that ticket, and is
    /// refused unless the device is still in the <see cref="DeviceState.Initializing"/> that
    /// call began (issue #943).
    /// </param>
    private bool TryCommitTransition(DeviceState next, out StateChangeQueue.Change? change, long? ticket = null)
    {
        change = null;
        DeviceState current;
        lock (_lifecycleTransitionLock)
        {
            current = _state;

            if (ticket is { } held && held != _lifecycleVersion)
            {
                // Falls through to the refusal below: the state belongs to someone else now.
            }
            else if (current == next)
            {
                return true;
            }
            else if (DeviceLifecycleTable.IsAllowed(current, next))
            {
                change = CommitChange(next);
                return true;
            }
        }

        if (ticket.HasValue)
        {
            SafeLog(() => _logger.LogDebug(
                "[Lifecycle] Device '{DeviceName}' stayed on {Current}: the initialization reporting {Next} no longer owns the state.",
                Name,
                current,
                next));

            return false;
        }

        SafeLog(() => _logger.LogDebug(
            "[Lifecycle] Device '{DeviceName}' stayed on {Current}: the transition table does not permit {Next}.",
            Name,
            current,
            next));

        return false;
    }

    /// <summary>Writes the state. The caller holds <see cref="_lifecycleTransitionLock"/>.</summary>
    private StateChangeQueue.Change CommitChange(DeviceState next)
    {
        var change = _stateChanges.Enqueue(_state, next);
        _state = next;
        _lifecycleVersion++;
        return change;
    }

    /// <summary>
    /// Starts an initialization: moves the device to <see cref="DeviceState.Initializing"/> and
    /// hands the caller the ticket its result must be reported with (issue #943).
    /// </summary>
    /// <param name="ticket">The ticket for <see cref="TryCommitTransition"/>, when this returns <c>true</c>.</param>
    /// <param name="completion">What the caller completes with its result, when this returns <c>true</c>.</param>
    /// <param name="inFlight">
    /// When this returns <c>false</c> because another call is already initializing this
    /// connection, that call's result. <c>null</c> when the table refused the change.
    /// </param>
    /// <param name="observed">
    /// The value the device was on when this looked, read under the lock. A caller that was
    /// refused decides what to say from this and not from a second read, which a drop or a
    /// disconnect could have moved in between.
    /// </param>
    /// <param name="change">
    /// What to <see cref="Announce"/>, when this returns <c>true</c>.
    /// </param>
    /// <returns><c>true</c> if the caller now owns the initialization of this connection.</returns>
    private bool TryBeginInitialization(
        out long ticket,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TaskCompletionSource? completion,
        out Task? inFlight,
        out DeviceState observed,
        out StateChangeQueue.Change? change)
    {
        ticket = 0;
        change = null;
        completion = null;
        inFlight = null;

        lock (_lifecycleTransitionLock)
        {
            observed = _state;
            if (_state == DeviceState.Initializing)
            {
                if (_initializationCompletion is { } running && _initializationTicket == _lifecycleVersion)
                {
                    inFlight = running.Task;
                    return false;
                }

                // Initializing with no call behind it: nothing to wait for, so take it over.
            }
            else if (DeviceLifecycleTable.IsAllowed(_state, DeviceState.Initializing))
            {
                change = CommitChange(DeviceState.Initializing);
            }
            else
            {
                return false;
            }

            ticket = _lifecycleVersion;
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _initializationTicket = ticket;
            _initializationCompletion = completion;
            return true;
        }
    }

    /// <summary>
    /// Whether the device is still in the <see cref="DeviceState.Initializing"/> that the
    /// initialization holding <paramref name="ticket"/> began.
    /// </summary>
    private bool OwnsInitialization(long ticket)
    {
        lock (_lifecycleTransitionLock)
        {
            return ticket == _lifecycleVersion;
        }
    }

    /// <summary>
    /// The initialization running on the current flow, or <c>null</c>. Everything it sends is held
    /// to the connection it began on (issue #1246).
    /// </summary>
    /// <remarks>
    /// On the flow rather than passed along, because much of what an initialization sends goes
    /// through members a subclass can override, whose signatures have no room for it.
    /// </remarks>
    private readonly AsyncLocal<InitializationFlow?> _initializationFlow = new();

    /// <summary>One run of <see cref="InitializeAsync"/>.</summary>
    /// <param name="ticket">The ticket from <see cref="TryBeginInitialization"/>.</param>
    /// <param name="producer">
    /// The producer of the connection the ticket is for. A command queued on it reaches that
    /// connection or none, however long after a check it is queued: a teardown disposes it, and the
    /// next connect builds another.
    /// </param>
    private sealed class InitializationFlow(long ticket, IMessageProducer<string>? producer)
    {
        internal long Ticket { get; } = ticket;

        internal IMessageProducer<string>? Producer { get; } = producer;

        /// <summary>
        /// Set just before the initialization reports its result, so that neither a handler of that
        /// change nor work a subclass started from an initialization hook is held to it afterwards.
        /// </summary>
        internal volatile bool Ended;
    }

    /// <summary>The initialization the current flow is still held to, if any.</summary>
    private InitializationFlow? RunningInitialization =>
        _initializationFlow.Value is { Ended: false } flow ? flow : null;

    /// <summary>
    /// Throws when the current flow is an initialization whose connection has ended. Does nothing on
    /// any other flow.
    /// </summary>
    private void ThrowIfInitializationOvertaken()
    {
        if (RunningInitialization is { } flow && !OwnsInitialization(flow.Ticket))
        {
            throw InitializationOvertaken();
        }
    }

    private DeviceNotConnectedException InitializationOvertaken() => new(
        ConnectionChangedDuringInitialization,
        isShuttingDown: _state is DeviceState.Disposed or DeviceState.Disconnecting);

    /// <summary>
    /// Runs <paramref name="write"/> as one step with the check that the initialization on the
    /// current flow still owns the device, so that it never replaces what a later one has set.
    /// </summary>
    private void WriteWhileInitializing(Action write)
    {
        lock (_lifecycleTransitionLock)
        {
            if (RunningInitialization is { } flow && flow.Ticket != _lifecycleVersion)
            {
                throw InitializationOvertaken();
            }

            write();
        }
    }

    /// <summary>
    /// The second half of <see cref="TryTransition"/>: lets the library react to a change, then
    /// raises <see cref="StateChanged"/> for it in its turn. Nothing in the caller may come after
    /// this that a handler's own connect or disconnect could invalidate.
    /// </summary>
    /// <param name="change">The change to announce, or <c>null</c> if there was none.</param>
    private void Announce(StateChangeQueue.Change? change)
    {
        if (change == null)
        {
            return;
        }

        try
        {
            OnStateChanged(change.Previous, change.Current);
        }
        catch (Exception ex)
        {
            // A transition is never allowed to fail: on the drop path an escaping exception used to
            // skip the reconnect start and unwind into the transport before it had released the
            // port handle (issue #494).
            RaiseDeviceError(DeviceErrorSource.StateNotification, ex);
        }
        finally
        {
            if (change.Current is DeviceState.Connecting or DeviceState.Disconnecting)
            {
                // The start of a connect or a disconnect. Raised while it runs: told afterwards,
                // these two would say nothing. Nothing else is raised with them.
                _stateChanges.PublishAlone(change);
                _lifecycleGate.RunOnceReleased(_stateChanges.DeliverRest);
            }
            else
            {
                // Every other change made during one is its outcome, and waits until the next may
                // start: a handler may block on a connect or disconnect made from another thread.
                _lifecycleGate.RunOnceReleased(() => _stateChanges.Publish(change));
            }
        }
    }

    /// <summary>
    /// Marks a live session as being torn down, so nothing new starts on it and a drop during the
    /// teardown is not reported as a lost connection.
    /// </summary>
    /// <returns>
    /// <c>false</c> if a handler of that change built a new session, by disconnecting and
    /// connecting again from inside it. What this caller came to tear down is already gone, and the
    /// session that is up now is not its to touch.
    /// </returns>
    private bool BeginTeardown()
    {
        if (!DeviceLifecycleTable.IsLive(_state) || !TryTransition(DeviceState.Disconnecting))
        {
            return true;
        }

        return _state != DeviceState.Connecting && !DeviceLifecycleTable.IsLive(_state);
    }

    /// <summary>
    /// Tells a derived device inside this library that its state has changed, on the thread that
    /// changed it and before consumers are notified on <see cref="StateChanged"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Internal rather than protected: this is wiring between this class and the collaborators
    /// the library ships, not an extension point. It exists because some of those collaborators
    /// hold work that only makes sense on a live session — the live-sample enumerations behind
    /// <see cref="DaqifiStreamingDevice.StreamSamplesAsync"/>, which used to park forever once
    /// the device went away (issue #496).
    /// </para>
    /// <para>
    /// Not a <see cref="StateChanged"/> subscription, because delivery of that event may be left to
    /// another thread or put off until a handler returns. A session the handler builds meanwhile
    /// must not be the one that gets cleaned up.
    /// </para>
    /// <para>
    /// An override that throws is reported on <see cref="ErrorOccurred"/> and the transition
    /// completes regardless, exactly as for a consumer's handler (issue #494).
    /// </para>
    /// </remarks>
    /// <param name="previous">The state the device left.</param>
    /// <param name="current">The state the device moved to.</param>
    internal virtual void OnStateChanged(DeviceState previous, DeviceState current)
    {
    }

    /// <summary>
    /// Occurs on every change of <see cref="State"/>, in the order the changes were made.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Raised one event at a time, on an arbitrary thread: usually the one that
    /// made the change — for a drop, a background watchdog or reader thread — or the one already
    /// raising an earlier event. A change made while a handler runs, by that handler or by another
    /// thread, is raised after the handler returns, so a handler must not wait for a later event,
    /// and <see cref="State"/> may already be further on than
    /// <see cref="DeviceStateChangedEventArgs.CurrentState"/>.
    /// </para>
    /// <para>
    /// <see cref="DeviceState.Connecting"/> and <see cref="DeviceState.Disconnecting"/> are raised by
    /// a connect or disconnect that is still running, which waits for the handler. Another one
    /// started elsewhere waits for that operation to finish, so a handler of these two must not block
    /// on it; calling <see cref="Connect"/> or <see cref="Disconnect"/> itself is fine. Every other
    /// event is raised with no operation in progress on the thread raising it and no lock held.
    /// </para>
    /// <para>
    /// A subscriber that throws (a UI framework's cross-thread
    /// <see cref="InvalidOperationException"/> is the usual one) is isolated, from the
    /// transition and from the other subscribers: the exception is reported on
    /// <see cref="ErrorOccurred"/> as <see cref="DeviceErrorSource.StateNotification"/> and the
    /// transition completes regardless.
    /// </para>
    /// </remarks>
    public event EventHandler<DeviceStateChangedEventArgs>? StateChanged;

    /// <summary>
    /// Reports a <see cref="StateChanged"/> subscriber that threw. Logs and raises
    /// <see cref="ErrorOccurred"/>, both isolated: a state change is never allowed to fail.
    /// </summary>
    /// <remarks>
    /// The drop path is what makes this load-bearing (issue #494). A drop runs
    /// <c>transport.HandleConnectionLost</c> → <see cref="OnTransportStatusChanged"/> →
    /// this event for <see cref="DeviceState.Lost"/> → <c>ReconnectSupervisor.BeginIfEnabled</c>, all
    /// on one thread.
    /// An escaping subscriber exception used to skip the reconnect start entirely (so
    /// <see cref="ReconnectOptions.Enabled"/> silently did nothing) and unwind back into the
    /// transport before it had released the port handle, leaving the OS port claimed until the
    /// process exited. It then vanished into a background loop's catch, so the consumer saw a
    /// dead, unreconnectable device with no error at all.
    /// </remarks>
    private void ReportStateSubscriberError(Exception error) =>
        RaiseDeviceError(DeviceErrorSource.StateNotification, error);

    /// <summary>
    /// Occurs when a message is received from the device.
    /// </summary>
    /// <remarks>
    /// A handler that throws costs neither the other handlers nor the decoding of the frame; the
    /// exception is reported on <see cref="ErrorOccurred"/> as
    /// <see cref="DeviceErrorSource.MessageConsumer"/>.
    /// </remarks>
    public event EventHandler<MessageReceivedEventArgs>? MessageReceived;

    /// <summary>
    /// Occurs when an inbound protobuf message is classified as a status message by the
    /// internal <see cref="ProtobufProtocolHandler"/>. Raised in addition to the
    /// undifferentiated <see cref="MessageReceived"/> event, so consumers that only need
    /// the status/stream classification don't have to re-run <c>CanHandle</c> /
    /// <c>DetectMessageType</c> over the same frame themselves.
    /// </summary>
    public event EventHandler<MessageReceivedEventArgs>? StatusMessageReceived;

    /// <summary>
    /// Occurs when an inbound protobuf message is classified as a streaming data message by
    /// the internal <see cref="ProtobufProtocolHandler"/>. Raised in addition to the
    /// undifferentiated <see cref="MessageReceived"/> event, so consumers that only need
    /// the status/stream classification don't have to re-run <c>CanHandle</c> /
    /// <c>DetectMessageType</c> over the same frame themselves.
    /// </summary>
    public event EventHandler<MessageReceivedEventArgs>? StreamMessageReceived;

    /// <summary>
    /// Occurs when channels have been populated from a device status message.
    /// </summary>
    /// <remarks>
    /// A handler that throws costs neither the other handlers nor a connect in progress; the
    /// exception is reported on <see cref="ErrorOccurred"/> as
    /// <see cref="DeviceErrorSource.MessageConsumer"/>.
    /// </remarks>
    public event EventHandler<ChannelsPopulatedEventArgs>? ChannelsPopulated;

    /// <summary>
    /// Occurs when a message queued via <see cref="Send{T}"/> fails to write to the device.
    /// </summary>
    /// <remarks>
    /// <see cref="Send{T}"/> is fire-and-forget, so this is the only way a caller can learn
    /// that a specific command never reached the device (issue #408) — a warning is also
    /// logged, but subscribing here lets a caller react (e.g. retry, surface a UI warning)
    /// instead of only reading it from logs. Raised on the producer's background thread and
    /// purely observational: it does not change <see cref="State"/> or stop the queue.
    /// </remarks>
    public event EventHandler<MessageSendFailedEventArgs<string>>? SendFailed;

    /// <summary>
    /// Occurs when something fails on one of the device's background threads: a read from the
    /// transport stream, a parse, a dispatch to a subscriber, or the decode of a streaming frame.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Silence used to be the only symptom of these failures (issue #378) — a stream that cannot
    /// be read and a stream that cannot be decoded both looked exactly like a device sending
    /// nothing. This is the one place to answer "why am I getting no samples".
    /// </para>
    /// <para>
    /// <b>Observational only.</b> Raising this never changes device behaviour: no tear-down, no
    /// retry, no <see cref="State"/> change, and a single bad frame is still isolated so the
    /// stream survives it. Deciding that a link is actually dead is separate, and arrives as
    /// <see cref="DeviceState.Lost"/> on <see cref="StateChanged"/> (issue #377). Every
    /// error raised here is also written to the device's <c>ILogger</c>, so it stays visible with
    /// no subscriber attached.
    /// </para>
    /// <para>
    /// <b>Throttle policy.</b> A systematic failure repeats at the frame rate, so raises are
    /// collapsed per bucket, where a bucket is
    /// (<see cref="DeviceErrorEventArgs.Source"/>, exception type):
    /// </para>
    /// <list type="bullet">
    /// <item><description>The first occurrence in a bucket is always raised, immediately.</description></item>
    /// <item><description>
    /// After that, a bucket raises at most once every five seconds. Occurrences in between are
    /// counted and reported as <see cref="DeviceErrorEventArgs.SuppressedCount"/> on the next
    /// raise, so a storm is visible as a number rather than as thousands of events.
    /// </description></item>
    /// <item><description>
    /// Buckets are independent: a new kind of failure is raised at once even while another kind
    /// is being collapsed.
    /// </description></item>
    /// </list>
    /// <para>
    /// Raised on a background thread (the reader loop, or whichever thread decoded the frame), so
    /// handlers should do the minimum and push real work elsewhere. A handler that throws is
    /// caught and ignored — it can never disturb reading or streaming.
    /// </para>
    /// </remarks>
    public event EventHandler<DeviceErrorEventArgs>? ErrorOccurred;

    /// <summary>
    /// Collapses repeated background failures so a systematic fault stays visible without
    /// storming <see cref="ErrorOccurred"/>. See that event for the documented policy.
    /// </summary>
    private DeviceErrorThrottle _errorThrottle = new();

    /// <summary>
    /// Test seam: replaces the background-error throttle, so a test can widen the collapsing
    /// window far beyond the default instead of racing it. Never called in production.
    /// </summary>
    /// <remarks>
    /// A test that wants to prove a reconnect clears the throttle otherwise has to observe two
    /// errors inside the default five-second window — which makes the result depend on how
    /// quickly the machine happened to run, in both directions: too slow and the second error
    /// is due anyway (the test passes without proving anything), tighten the bound and a loaded
    /// CI box fails a correct implementation. Widening the window removes the clock from the
    /// question entirely. Call before connecting; the field is read from background threads.
    /// </remarks>
    /// <param name="throttle">The throttle to use.</param>
    internal void SetErrorThrottleForTesting(DeviceErrorThrottle throttle)
    {
        _errorThrottle = throttle ?? throw new ArgumentNullException(nameof(throttle));
    }

    /// <summary>
    /// The clock every time-dependent internal on this device reads: the text exchange's
    /// deadlines, the outbound drain barrier, the reconnect backoff ladder, the channel
    /// population wait and the SD card operations (issue #637).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Defaults to <see cref="TimeProvider.System"/>, so production behaviour is exactly what
    /// it was: <c>TimeProvider.System.GetTimestamp()</c> is <c>Stopwatch.GetTimestamp()</c> and
    /// <c>Task.Delay(d, TimeProvider.System, ct)</c> is <c>Task.Delay(d, ct)</c>. Nothing here
    /// changes a timeout, a delay or an ordering.
    /// </para>
    /// <para>
    /// Deliberately internal rather than a constructor parameter. Exposing a
    /// <see cref="TimeProvider"/> on the public surface — on <c>DeviceConnectionOptions</c> or
    /// <c>ReconnectOptions</c> — is a separate decision with a real API cost now that the
    /// surface is tracked (issue #636), and #637 defers it. This seam is what the tests need
    /// and nothing more.
    /// </para>
    /// </remarks>
    private TimeProvider _timeProvider = TimeProvider.System;

    /// <summary>
    /// Test seam: replaces the clock the device's time-dependent internals read, so a test can
    /// drive a multi-second deadline with <c>FakeTimeProvider.Advance</c> instead of waiting
    /// for it. Never called in production.
    /// </summary>
    /// <remarks>
    /// Call before connecting. The field is read from background threads (the reconnect loop,
    /// the text exchange's wait loop), and swapping it under a live session would move
    /// deadlines that are already in flight.
    /// </remarks>
    /// <param name="timeProvider">The clock to use.</param>
    internal void SetTimeProviderForTesting(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <summary>
    /// The clock this device's collaborators read; see <see cref="_timeProvider"/>.
    /// </summary>
    internal TimeProvider Clock => _timeProvider;

    /// <summary>
    /// The logger this device's diagnostics go to, for the collaborators a derived device owns.
    /// </summary>
    internal ILogger DiagnosticsLogger => _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="DaqifiDevice"/> class with no transport.
    /// </summary>
    /// <remarks>
    /// For a derived class that stands in for a device, such as a test double. With no transport,
    /// <see cref="Connect"/> opens nothing and still reports connected, and a <see cref="Send{T}"/>
    /// that is not overridden throws <see cref="InvalidOperationException"/>. To reach a real device
    /// use <see cref="DaqifiDeviceFactory"/>.
    /// </remarks>
    /// <param name="name">The name of the device.</param>
    protected DaqifiDevice(string name)
        : this(name, logger: null)
    {
    }

    /// <inheritdoc cref="DaqifiDevice(string)"/>
    /// <param name="name">The name of the device.</param>
    /// <param name="logger">Logger for device diagnostics; a no-op logger is used when null.</param>
    protected DaqifiDevice(string name, ILogger? logger)
    {
        Name = name;
        _logger = logger ?? NullLogger.Instance;
        _channelPopulator = new StatusChannelPopulator(_logger, () => Name);
        _lifecycleGate = new LifecycleGate(
            _logger,
            () => Name,
            () => LifecycleLockTimeout,
            () => TeardownLockTimeout);
        _textExchange = new TextExchangeEngine(this);
        _operations = new OperationSerializer(this);
        _reconnect = new ReconnectSupervisor(this);
        _stateChanges = new StateChangeQueue(this, () => StateChanged, ReportStateSubscriberError);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DaqifiDevice"/> class that writes to a stream.
    /// </summary>
    /// <remarks>
    /// For a derived class that stands in for a device. The stream is only written to; nothing
    /// reads replies from it.
    /// </remarks>
    /// <param name="name">The name of the device.</param>
    /// <param name="stream">The stream commands are written to.</param>
    /// <param name="logger">Logger for device diagnostics; a no-op logger is used when null.</param>
    protected DaqifiDevice(string name, Stream stream, ILogger? logger)
        : this(name, logger)
    {
        _messageProducer = new MessageProducer<string>(stream);
        _messageProducer.SendFailed += OnMessageSendFailed;
        _directStream = stream;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DaqifiDevice"/> class with a transport.
    /// </summary>
    /// <param name="name">The name of the device.</param>
    /// <param name="transport">The transport for device communication.</param>
    /// <param name="logger">Optional logger for device diagnostics; a no-op logger is used when null.</param>
#pragma warning disable RS0027 // The protected Stream overload ties on parameter count; the second parameter's type tells them apart.
    public DaqifiDevice(string name, IStreamTransport transport, ILogger? logger = null)
#pragma warning restore RS0027
        : this(name, logger)
    {
        _transport = transport;

        // Subscribe to transport status changes
        _transport.StatusChanged += OnTransportStatusChanged;
    }

    #region Lifecycle serialization (issue #379)

    /// <summary>
    /// Serializes connect against disconnect, on both the synchronous and the asynchronous
    /// paths, so the device never drives its transport from two threads at once. See
    /// <see cref="LifecycleGate"/> for why that invariant exists and what each contention
    /// policy does.
    /// </summary>
    /// <remarks>
    /// The timeouts are handed over as delegates so the gate reads them at the moment of
    /// contention: they are <c>virtual</c> below precisely so a test can shorten them, and a
    /// test subclass sets its override through an <c>init</c> property that runs after this
    /// constructor. Reading them here would capture the defaults and ignore every override.
    /// </remarks>
    private readonly LifecycleGate _lifecycleGate;

    /// <summary>
    /// How long <see cref="Connect"/> waits for a lifecycle operation already in flight before
    /// giving up. Overridable for tests, mirroring <c>SdCardDownloadTimeout</c>.
    /// </summary>
    internal virtual TimeSpan LifecycleLockTimeout => TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long <see cref="Disconnect"/> waits for a lifecycle operation already in flight
    /// before abandoning the wait. Far more generous than
    /// <see cref="LifecycleLockTimeout"/> because a teardown that gives up early is a teardown
    /// that did not happen. Overridable for tests, mirroring <c>SdCardDownloadTimeout</c>.
    /// </summary>
    internal virtual TimeSpan TeardownLockTimeout => TimeSpan.FromSeconds(30);

    /// <summary>
    /// Which way the caller last pointed the device.
    /// </summary>
    /// <remarks>
    /// The session epoch that <see cref="ReconnectSupervisor"/> owns says <i>that</i> a caller
    /// superseded the reconnect loop; this says <i>what they wanted</i>, which is what decides
    /// how the loop unwinds. <see cref="Connect"/> is a blocking, multi-second operation, so a
    /// caller can always land in the middle of one — no amount of checking beforehand avoids
    /// that, and by the time the loop looks again it may be holding a session it has just
    /// brought up. If the caller wants the device down, that session is the loop's own doing and
    /// has to go back down with it; if the caller wants it up, it is theirs and must be left
    /// strictly alone. Read on the connect paths too, by
    /// <see cref="HonourTeardownRaisedDuringConnect"/>.
    /// </remarks>
    private volatile bool _callerWantsDisconnected;

    #endregion

    #region Operation serialization (issue #342)

    /// <summary>
    /// The most messages <see cref="Send{T}"/> will park while another flow owns the device
    /// before it starts discarding the oldest of them.
    /// </summary>
    /// <remarks>
    /// Exclusive operations can be very long — an SD card download is allowed thirty minutes and
    /// a firmware update longer — so an uncapped backlog grows with the sender's rate for as
    /// long as the operation runs, and then fires every one of those stale commands at the
    /// device in a burst when it ends. The cap is far above any backlog an ordinary text query
    /// can build (those are measured in milliseconds), so it only ever engages on the long
    /// exclusive operations it exists for.
    /// </remarks>
    public const int DefaultMaximumDeferredSends = 1024;

    /// <summary>
    /// The live backlog cap. A seam for tests, which need a small cap to reach the drop path in
    /// bounded time; production always reads <see cref="DefaultMaximumDeferredSends"/>. Values below
    /// one are clamped, so an override can never make the append path throw.
    /// </summary>
    internal virtual int MaxDeferredSends => DefaultMaximumDeferredSends;

    /// <summary>
    /// Gets the cumulative number of messages passed to <see cref="Send{T}"/> that were
    /// discarded because the backlog of messages parked during an exclusive operation was full
    /// (drop-oldest policy, capped at <see cref="DefaultMaximumDeferredSends"/>). A non-zero and
    /// growing value means commands are being issued faster than a long-running exclusive
    /// operation can let them out.
    /// </summary>
    public long DroppedDeferredSendCount => _operations.DroppedDeferredSendCount;

    /// <inheritdoc cref="OperationSerializer.HasDeferredSends"/>
    internal bool HasDeferredSends => _operations.HasDeferredSends;

    /// <summary>
    /// How long the text exchange lets the outbound queue drain before it takes the stream.
    /// </summary>
    /// <remarks>
    /// Short on purpose: it is only covering messages queued microseconds before the exchange
    /// opened, and the exchange has its own stale-line boundary as a backstop.
    /// </remarks>
    internal virtual TimeSpan OutboundDrainWait => TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Runs <paramref name="operation"/> with exclusive use of the device: no other operation,
    /// text query or command send from another thread runs alongside it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Individual calls are already safe to make from any thread. This exists for the case a
    /// single call cannot express — a <b>sequence</b> that must not be split, such as "set the
    /// direction, then drive the pin" or "set duty, then frequency, then enable". Without it,
    /// two threads each doing that can have their commands interleaved and leave the device in
    /// a state neither asked for.
    /// </para>
    /// <para>
    /// While the operation runs, a <see cref="Send{T}"/> from another thread is <b>deferred</b>,
    /// not blocked: it returns immediately, as fire-and-forget always has, and the message goes
    /// out in order once this operation finishes. Text queries from other threads wait, exactly
    /// as they already waited for each other. A long operation paired with a busy sender can
    /// park more than the backlog holds, in which case the oldest parked messages are dropped —
    /// see <see cref="Send{T}"/> and <see cref="DroppedDeferredSendCount"/>.
    /// </para>
    /// <para>
    /// Reentrant on the same logical flow, so the body is free to call anything on the device,
    /// including the SD card and diagnostic methods that open a text exchange of their own, and
    /// including <see cref="Disconnect"/>. <see cref="Connect"/> is the one exception worth
    /// knowing about: it takes the lifecycle lock, which a concurrent <see cref="Disconnect"/>
    /// takes <i>before</i> this one, so reconnecting from inside an exclusive block can cost
    /// both sides their bounded wait. Reconnect outside the block.
    /// </para>
    /// <para>
    /// Keep the body short and do not fan out inside it: work started with
    /// <c>Task.Run</c>/<c>_ = SomethingAsync()</c> inherits the flow's ownership of the lock, so
    /// it would not be deferred and could still interleave. Teardown does not wait forever
    /// either — <see cref="Disconnect"/> gives an in-flight operation a bounded courtesy wait
    /// and then tears down regardless.
    /// </para>
    /// </remarks>
    /// <param name="operation">The sequence to run exclusively.</param>
    /// <param name="cancellationToken">Observed while waiting for the lock, then handed to the operation.</param>
    /// <returns>A task that completes when the operation has finished.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device has been disposed.</exception>
    /// <exception cref="OperationCanceledException">Thrown when cancelled while waiting for the lock.</exception>
    public Task RunExclusiveAsync(
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        return RunExclusiveAsync<object?>(
            async ct =>
            {
                await operation(ct).ConfigureAwait(false);
                return null;
            },
            cancellationToken);
    }

    /// <inheritdoc cref="RunExclusiveAsync(Func{CancellationToken, Task}, CancellationToken)"/>
    /// <typeparam name="TResult">The type the operation produces.</typeparam>
    /// <returns>The operation's result.</returns>
    public async Task<TResult> RunExclusiveAsync<TResult>(
        Func<CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        // Delegated whole: the ownership flag the body must observe is an AsyncLocal written in
        // the serializer's own frame, and the body is that frame's callee. Awaiting here keeps
        // it that way — see OperationSerializer.RunExclusiveAsync.
        return await _operations.RunExclusiveAsync(operation, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <see cref="RunExclusiveAsync(Func{CancellationToken, Task}, CancellationToken)"/> for an
    /// operation its starter may give up on while it is still running: once
    /// <paramref name="abandonedSignal"/> is cancelled, <see cref="Disconnect"/> and
    /// <see cref="DisconnectAsync"/> no longer wait for this operation to release the lock
    /// (issue #1097).
    /// </summary>
    /// <param name="operation">The sequence to run exclusively.</param>
    /// <param name="abandonedSignal">Cancelled when the starter gives up on the operation.</param>
    /// <param name="cancellationToken">Observed while waiting for the lock, then handed to the operation.</param>
    /// <returns>A task that completes when the operation has finished.</returns>
    internal async Task RunAbandonableExclusiveAsync(
        Func<CancellationToken, Task> operation,
        CancellationToken abandonedSignal,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);

        // Awaited here for the same reason as RunExclusiveAsync<TResult>.
        await _operations.RunExclusiveAsync<object?>(
            async ct =>
            {
                await operation(ct).ConfigureAwait(false);
                return null;
            },
            cancellationToken,
            abandonedSignal).ConfigureAwait(false);
    }

    #endregion

    /// <summary>
    /// Connects to the device.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Blocks the calling thread until the transport is open. <see cref="ConnectAsync"/> is the
    /// non-blocking, cancellable equivalent and is preferred on a UI thread; this overload is
    /// kept for callers that are not async themselves.
    /// </para>
    /// <para>
    /// A caller-issued connect supersedes any automatic reconnect in progress: the loop is
    /// cancelled and unwinds without touching the session this call establishes. Cancelling it
    /// does not stop it instantly — an attempt already inside a blocking transport connect runs
    /// to completion — so this waits for any connect or disconnect in flight rather than
    /// running alongside it, and throws if one is still in flight after
    /// <see cref="LifecycleLockTimeout"/>. Nothing has been opened in that case, so the call is
    /// safe to retry.
    /// </para>
    /// </remarks>
    /// <exception cref="TimeoutException">
    /// Thrown when another connect or disconnect was still in progress after
    /// <see cref="LifecycleLockTimeout"/>. Nothing was opened.
    /// </exception>
    public void Connect()
    {
        _callerWantsDisconnected = false;
        ConnectCore(_reconnect.Supersede());
    }

    /// <summary>
    /// The body of <see cref="Connect"/>, without the reconnect-supersede step — the reconnect
    /// loop calls this so it does not cancel itself.
    /// </summary>
    /// <param name="sessionEpoch">
    /// The epoch the session is built for. A drop found during the connect belongs to it, and not to
    /// a caller who has superseded this connect and is waiting for it to finish.
    /// </param>
    private void ConnectCore(int sessionEpoch)
    {
        try
        {
            _lifecycleGate.Run(() => ConnectCoreUnsynchronized(sessionEpoch), LifecycleContention.Fail);
        }
        catch
        {
            // It may never have had its turn, and a session it left alone is still to be recovered.
            SettleEpoch(sessionEpoch);
            throw;
        }

        HonourTeardownRaisedDuringConnect();
    }

    /// <inheritdoc cref="ConnectCore"/>
    private async Task ConnectCoreAsync(int sessionEpoch, CancellationToken cancellationToken)
    {
        try
        {
            await _lifecycleGate.RunAsync(
                () => ConnectCoreUnsynchronizedAsync(sessionEpoch, cancellationToken),
                LifecycleContention.Fail,
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // See ConnectCore.
            SettleEpoch(sessionEpoch);
            throw;
        }

        HonourTeardownRaisedDuringConnect();
    }

    /// <summary>
    /// Closes a connection this call established if a teardown landed while it was in flight.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Matters in the one case where the caller's <see cref="Disconnect"/> could not do it
    /// itself: a connect wedged in uncancellable native I/O holds the lifecycle lock long enough
    /// for the teardown to abandon its wait, so the teardown returns having deliberately left
    /// the transport alone — and whatever this connect goes on to build would otherwise be live,
    /// with a reader running, after the caller was told the device was disconnected.
    /// </para>
    /// <para>
    /// Shared by both connect entry points rather than living in the reconnect loop:
    /// <c>ReconnectSupervisor.AbandonIfSuperseded</c> covers the same ground for a reconnect
    /// attempt, but it is part of the loop and never runs for a caller's own connect.
    /// </para>
    /// <para>
    /// The ordering is not a race: <see cref="Disconnect"/> sets the flag <i>before</i> it
    /// contends for the lock, and this reads it <i>after</i> releasing it. A teardown that
    /// abandoned must therefore have been waiting while the connect still held the lock, so its
    /// write always happens-before this read.
    /// </para>
    /// </remarks>
    private void HonourTeardownRaisedDuringConnect()
    {
        if (!_callerWantsDisconnected && _state != DeviceState.Disposed)
        {
            return;
        }

        SafeLog(() => _logger.LogWarning(
            "[Lifecycle] Device '{DeviceName}' was disconnected while this connect was in flight; "
            + "closing the connection it established.",
            Name));

        DisconnectCore(DeviceState.Disconnected);
    }

    private void ConnectCoreUnsynchronized(int sessionEpoch)
    {
        // A lost connection leaves the pumps bound to the dead stream (see DeviceState.Lost).
        // Tear that session down the way the reconnect loop does, so this connect builds new pumps
        // over the stream it is about to open and does not keep sending to the old one.
        if (_state == DeviceState.Lost)
        {
            DisconnectCoreUnsynchronized(DeviceState.Lost);
        }

        BeginConnect();

        var transportConnected = false;
        try
        {
            // Connect transport if available
            BlockOnTransport(static transport => transport.ConnectAsync());
            transportConnected = true;

            CompleteConnect(sessionEpoch);
        }
        catch
        {
            FailConnect();

            // See ConnectCoreUnsynchronizedAsync.
            if (_transport != null)
            {
                StopMessagePumps();
                if (transportConnected)
                {
                    BlockOnTransport(_ => SafeDisconnectTransportAsync());
                }
            }

            throw;
        }
    }

    /// <summary>
    /// Runs a transport operation to completion on the calling thread, for <see cref="Connect"/>
    /// and <see cref="Disconnect"/>. Does nothing on a device without a transport.
    /// </summary>
    /// <remarks>
    /// The caller's <see cref="SynchronizationContext"/> is set aside for the duration. Core's own
    /// transports never resume on it, but a transport is also a consumer's to implement, and one
    /// plain <c>await</c> in it would otherwise post its continuation to the very thread blocked
    /// here: a UI thread would hang for good (issue #495).
    /// </remarks>
    private void BlockOnTransport(Func<IStreamTransport, Task> operation)
    {
        if (_transport == null)
        {
            return;
        }

        var callerContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            operation(_transport).GetAwaiter().GetResult();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(callerContext);
        }
    }

    /// <summary>
    /// Connects to the device, abandoning the attempt if <paramref name="cancellationToken"/>
    /// is signalled.
    /// </summary>
    /// <remarks>
    /// The asynchronous counterpart to <see cref="Connect"/>: it never blocks the calling
    /// thread on the transport handshake, and the token is threaded all the way down to
    /// <see cref="IStreamTransport.ConnectAsync(ConnectionRetryOptions?, CancellationToken)"/>,
    /// so an attempt can be given up mid-flight — including between retries, where the retry
    /// loop would otherwise keep dialling. A cancel that lands after the transport has come up
    /// closes it again, so a cancelled attempt never leaves a half-open connection behind.
    /// </remarks>
    /// <param name="cancellationToken">A cancellation token to observe while connecting.</param>
    /// <returns>A task representing the asynchronous connect operation.</returns>
    /// <exception cref="OperationCanceledException">Thrown when the attempt is canceled.</exception>
    /// <exception cref="TimeoutException">
    /// Thrown when another connect or disconnect was still in progress after
    /// <see cref="LifecycleLockTimeout"/>. Nothing was opened.
    /// </exception>
    // Deliberately not virtual, matching Connect(). A virtual async twin of a non-virtual sync
    // method is a trap: a subclass would override this one, leave Connect() unintercepted, and
    // get different behavior depending on which entry point the caller reached for.
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        _callerWantsDisconnected = false;
        await ConnectCoreAsync(_reconnect.Supersede(), cancellationToken).ConfigureAwait(false);
    }

    private async Task ConnectCoreUnsynchronizedAsync(int sessionEpoch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // See ConnectCoreUnsynchronized.
        if (_state == DeviceState.Lost)
        {
            await DisconnectCoreUnsynchronizedAsync(DeviceState.Lost, cancellationToken).ConfigureAwait(false);
        }

        BeginConnect();

        var transportConnected = false;
        try
        {
            if (_transport != null)
            {
                await _transport.ConnectAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                transportConnected = true;
            }

            cancellationToken.ThrowIfCancellationRequested();

            CompleteConnect(sessionEpoch);
        }
        catch
        {
            FailConnect();

            // The next connect keeps any pump it finds, so one left here would go on writing to a
            // dead stream while the device reads Connected (issue #1248). Not without a transport:
            // those pumps are over the caller's stream and nothing could build them again.
            if (_transport != null)
            {
                // Off the caller's thread for the same reason as in DisconnectCoreUnsynchronizedAsync.
                await Task.Run(StopMessagePumps, CancellationToken.None).ConfigureAwait(false);

                // The transport opened and then the connect failed or the caller gave up — close it
                // rather than leave a live connection owned by a device that reports itself
                // disconnected. Matters most for a reconnect loop (issue #379), where the leaked
                // handle would still be holding the serial port when the next attempt tries to
                // open it.
                if (transportConnected)
                {
                    await SafeDisconnectTransportAsync().ConfigureAwait(false);
                }
            }

            throw;
        }
    }

    /// <summary>
    /// Marks the device as connecting and opens a fresh error-reporting session. Shared entry
    /// point for <see cref="Connect"/> and <see cref="ConnectAsync"/>.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Thrown when the device has been disposed.</exception>
    /// <exception cref="InvalidOperationException">Thrown when called from inside a teardown of this device.</exception>
    private void BeginConnect()
    {
        // A reconnect is a new session: its first background failure should be reported
        // immediately rather than collapsed into a throttle window the previous session opened.
        // Lives here, not in Connect(), so the async path resets it too — the factory connects
        // through ConnectAsync, so leaving it on the sync path alone would mean the primary
        // connect path silently kept the previous session's throttle state (issue #378).
        _errorThrottle.Reset();

        if (TryTransition(DeviceState.Connecting))
        {
            return;
        }

        ObjectDisposedException.ThrowIf(_state == DeviceState.Disposed, this);
        throw new InvalidOperationException(
            $"Device '{Name}' cannot connect while its connection is being torn down.");
    }

    /// <summary>
    /// Builds (when needed) and starts the message pumps over the now-open transport, then
    /// marks the device connected. Shared by <see cref="Connect"/> and
    /// <see cref="ConnectAsync"/> so the sync and async paths cannot drift apart.
    /// </summary>
    /// <param name="sessionEpoch">See <see cref="ConnectCore"/>.</param>
    private void CompleteConnect(int sessionEpoch)
    {
        // Create message producer and consumer from transport if needed
        if (_transport != null)
        {
            // Read once, so both pumps are over the same connection.
            var stream = _transport.Stream;

            // A connect on a live device keeps its pumps, unless the link dropped during it and the
            // transport dialled again: then they are over the connection that is gone.
            if (_pumpStream != null && !ReferenceEquals(_pumpStream, stream))
            {
                StopMessagePumps();
            }

            _connection = (_transport as IStreamSessionSource)?.GetReaderSession(stream)?.Handle;

            // The reader/writer loops are the first thing to notice a device that has
            // gone away; a transport that can act on that gets told (issue #382).
            var healthSink = _transport as ITransportHealthSink;

            if (_messageProducer == null)
            {
                _messageProducer = new MessageProducer<string>(stream, healthSink: healthSink);
                _pumpStream = stream;
                _messageProducer.SendFailed += OnMessageSendFailed;
            }

            if (_messageConsumer == null)
            {
                // One reader for everything the device sends: protobuf frames, and the reply
                // lines of every text exchange, which switches this parser's framing rather than
                // putting a second reader on the stream (issue #900).
                _wireParser = new DeviceWireParser();
                _messageConsumer = new StreamMessageConsumer<WireMessage>(
                    stream,
                    _wireParser,
                    healthSink: healthSink);
                _pumpStream = stream;
            }

            // Read/parse/dispatch failures used to be raised into an event with no
            // subscribers (issue #378). '-=' first keeps a reconnect on the same consumer
            // instance from double-subscribing.
            _messageConsumer.ErrorOccurred -= OnConsumerErrorOccurred;
            _messageConsumer.ErrorOccurred += OnConsumerErrorOccurred;

            // Routed from the moment the reader starts, not from InitializeAsync: a text
            // exchange's reply lines arrive through this same subscription, and an exchange
            // can run on a device that was connected without being initialized. Frames that
            // arrive before InitializeAsync creates the protocol handler are dropped by the
            // handler's absence, exactly as they were when nothing was subscribed yet — on a
            // reconnect too, because StopMessagePumps clears the previous session's handler.
            DetachInboundMessages(_messageConsumer);
            AttachInboundMessages(_messageConsumer);
        }

        // Start message producer and consumer if available
        _messageProducer?.Start();
        _messageConsumer?.Start();

        SettleEpoch(sessionEpoch);

        if (!TryTransition(DeviceState.Connected))
        {
            CloseDisownedConnect();
            return;
        }

        // The transport reports a loss once, and one that landed before the line above was ignored
        // because the device was not live yet. The transport reads closed before it reports, so
        // either its event finds the device live or this finds the transport closed. No subscriber
        // has run since: their events wait until this connect lets go of the lifecycle gate, so the
        // session looked at here is still the one just built.
        if (_transport is { IsConnected: false })
        {
            _transportClosesBeforeReporting = true;
            HandleConnectionLost(_connection);
        }
    }

    /// <summary>
    /// Closes what a connect built after the device moved on without it: a teardown gave up waiting
    /// on the connect (<see cref="MarkDisconnectedWithoutTeardown"/>), or a handler disconnected
    /// from inside it. The device already reports the outcome that teardown settled on, so what
    /// this connect opened must not stay running behind that report.
    /// </summary>
    private void CloseDisownedConnect()
    {
        SafeLog(() => _logger.LogWarning(
            "[Lifecycle] Device '{DeviceName}' moved on while this connect was in flight; "
            + "closing the connection it established.",
            Name));

        StopMessagePumps();

        try
        {
            BlockOnTransport(static transport => transport.DisconnectAsync());
        }
        catch (Exception ex)
        {
            SafeLog(() => _logger.LogDebug(ex, "Failed to close the transport of a disowned connect."));
        }
    }

    /// <summary>
    /// Rolls the device's reported state back to disconnected after a failed or abandoned
    /// connect attempt.
    /// </summary>
    private void FailConnect()
    {
        TryTransition(DeviceState.Disconnected);
    }

    /// <summary>
    /// Best-effort transport close after a failed or cancelled connect, where an exception must not
    /// replace the one that says why the connect failed.
    /// </summary>
    private async Task SafeDisconnectTransportAsync()
    {
        if (_transport == null)
        {
            return;
        }

        try
        {
            await _transport.DisconnectAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SafeLog(() => _logger.LogDebug(
                ex,
                "Failed to close the transport after a failed connect attempt."));
        }
    }

    /// <summary>
    /// Disconnects from the device.
    /// </summary>
    /// <remarks>
    /// Waits up to 10 seconds to acquire the device operation lock before
    /// tearing down the consumer / producer / transport. This prevents
    /// a race where an in-flight <see cref="ExecuteTextCommandAsync(Action, TimeSpan?, TimeSpan?, Func{CancellationToken, Task}, Func{Task}, bool, CancellationToken)"/>
    /// is still collecting its reply (or a raw capture still holds the stream with the
    /// reader stopped) and Disconnect rips the transport out from under it. If the wait
    /// times out, Disconnect proceeds anyway — a stuck text exchange must not block
    /// teardown forever. The 10s budget covers the worst-case ExecuteTextCommandAsync
    /// hold time with default timeouts (maxWait of responseTimeout*5 = 5s by default
    /// + safety margin) and
    /// most custom-timeout callers; on timeout the in-flight exchange
    /// sees the teardown via the post-acquisition
    /// validation and bails out cleanly. Callers wanting a non-blocking
    /// disconnect should use <see cref="DisconnectAsync"/>.
    /// <para>
    /// Also waits for any connect or disconnect already in flight — an automatic reconnect
    /// attempt parked inside a blocking transport connect, typically — rather than tearing down
    /// alongside it. That wait is bounded by <see cref="TeardownLockTimeout"/>, generously,
    /// because <c>SerialPort.Open</c> is uncancellable and can wedge indefinitely; waiting on
    /// it without a bound would make this method — and therefore <see cref="Dispose"/> — hang
    /// forever. If the wait is abandoned, the device still reports
    /// <see cref="DeviceState.Disconnected"/>, but the transport is deliberately left to
    /// the stuck operation, which releases it when it finally returns. That outcome is logged
    /// at <b>error</b> level: it is a rare safety fallback rather than routine, it means a port
    /// is wedged and the transport was not released on the caller's schedule, and it is exactly
    /// the line an operator needs to still be there after log filtering. This never throws on
    /// contention.
    /// </para>
    /// </remarks>
    public void Disconnect()
    {
        // A user-issued teardown always beats an automatic reconnect: record the intent and
        // stop the loop before tearing anything down. Setting the flag first matters — a
        // reconnect already inside a blocking Connect() will finish it regardless, and this is
        // what tells it to put the session straight back down instead of leaving the device
        // quietly alive behind the caller's back.
        _callerWantsDisconnected = true;
        _reconnect.Supersede();
        DisconnectCore(DeviceState.Disconnected);
    }

    /// <summary>
    /// The body of <see cref="Disconnect"/>, parameterized by the status the device settles on.
    /// </summary>
    /// <param name="finalState">
    /// The status to report once teardown is done. <see cref="DeviceState.Disconnected"/>
    /// for a caller-issued disconnect; <see cref="DeviceState.Retrying"/> for the teardown
    /// the reconnect loop performs between attempts, which must not look to consumers like the
    /// session ended on purpose.
    /// </param>
    private void DisconnectCore(DeviceState finalState)
    {
        if (_lifecycleGate.Run(
                () => DisconnectCoreUnsynchronized(finalState),
                LifecycleContention.Abandon))
        {
            return;
        }

        MarkDisconnectedWithoutTeardown(finalState);
    }

    /// <inheritdoc cref="DisconnectCore"/>
    private async Task DisconnectCoreAsync(DeviceState finalState, CancellationToken cancellationToken)
    {
        if (await _lifecycleGate.RunAsync(
                () => DisconnectCoreUnsynchronizedAsync(finalState, cancellationToken),
                LifecycleContention.Abandon,
                cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        MarkDisconnectedWithoutTeardown(finalState);
    }

    /// <summary>
    /// Settles the device's reported state when teardown had to be abandoned.
    /// </summary>
    /// <remarks>
    /// The wait was abandoned because a lifecycle operation is stuck, most likely a
    /// <c>SerialPort.Open</c> wedged in uncancellable native I/O. Racing it would be the stream
    /// corruption the lifecycle lock exists to prevent, so the transport is left to the holder —
    /// which releases it once it unwedges, because <see cref="_callerWantsDisconnected"/> was
    /// set before this wait began and every connect path re-reads it after dropping the lock:
    /// <see cref="HonourTeardownRaisedDuringConnect"/> for a caller's own connect,
    /// <c>ReconnectSupervisor.AbandonIfSuperseded</c> for a reconnect attempt.
    /// <para>
    /// What can still be done safely is record the caller's intent at the device level. That is
    /// this class's own value, not the transport, so setting it cannot corrupt anything the stuck
    /// operation is doing — and without it the device would keep reporting itself connected after
    /// the caller had asked it not to.
    /// </para>
    /// </remarks>
    private void MarkDisconnectedWithoutTeardown(DeviceState finalState)
    {
        if (BeginTeardown())
        {
            TryTransition(finalState);
        }
    }

    private void DisconnectCoreUnsynchronized(DeviceState finalState)
    {
        if (!BeginTeardown())
        {
            return;
        }

        var lockAcquired = AcquireTextExchangeLockForTeardown();

        try
        {
            StopMessagePumps();

            // Disconnect transport if available
            BlockOnTransport(static transport => transport.DisconnectAsync());
        }
        finally
        {
            FinishDisconnect(lockAcquired, finalState);
        }
    }

    /// <summary>
    /// Disconnects from the device without blocking the calling thread.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The asynchronous counterpart to <see cref="Disconnect"/>, and the one to use on a UI
    /// thread: the courtesy wait for an in-flight text exchange (up to
    /// <see cref="TextExchangeTeardownWait"/>) is awaited rather than blocked on, and the
    /// remaining teardown — joining the reader/writer threads and closing the transport — is
    /// pushed off the caller's thread.
    /// </para>
    /// <para>
    /// <b>What the token does.</b> It shortens the courtesy wait: cancelling stops waiting for
    /// the in-flight exchange and proceeds straight to teardown, exactly as the timeout does.
    /// It never aborts the disconnect itself, and this method does not throw
    /// <see cref="OperationCanceledException"/> — a teardown abandoned half-way would leave
    /// producers, consumers and the transport in an indeterminate state, which is strictly
    /// worse than finishing. On return the device is always disconnected.
    /// </para>
    /// <para>
    /// <see cref="StateChanged"/> for <see cref="DeviceState.Disconnecting"/> may therefore be raised
    /// on the caller's thread and the one for <see cref="DeviceState.Disconnected"/> on a thread pool
    /// thread; marshal to your UI thread in the handler if that matters.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">A cancellation token to observe while disconnecting.</param>
    /// <returns>A task representing the asynchronous disconnect operation.</returns>
    // Not virtual, for the same reason as ConnectAsync.
    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        // Same intent-first ordering as Disconnect: see the comment there.
        _callerWantsDisconnected = true;
        _reconnect.Supersede();
        await DisconnectCoreAsync(DeviceState.Disconnected, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <see cref="DisconnectAsync"/>, but only for the session <paramref name="isSameSession"/>
    /// recognizes, asked once this call holds the lifecycle ownership that a connect also needs.
    /// </summary>
    /// <remarks>
    /// A connect that completed while this call waited has built a new session, which is not this
    /// caller's to tear down: the question is asked under the same ownership, so no connect can
    /// land between it and the teardown. Nor is the reconnect loop superseded for a session that
    /// is not the caller's. Owner review on #1172: a reboot's cleanup disconnected the board that
    /// had replaced the rebooted one.
    /// </remarks>
    /// <param name="isSameSession">True while the session the caller means is still the one up.</param>
    /// <param name="cancellationToken">Shortens the courtesy wait, as for <see cref="DisconnectAsync"/>.</param>
    internal async Task DisconnectSessionAsync(Func<bool> isSameSession, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(isSameSession);

        var settled = await _lifecycleGate.RunAsync(
            async () =>
            {
                if (!isSameSession())
                {
                    return;
                }

                _callerWantsDisconnected = true;
                _reconnect.Supersede();
                await DisconnectCoreUnsynchronizedAsync(DeviceState.Disconnected, cancellationToken).ConfigureAwait(false);
            },
            LifecycleContention.Abandon,
            cancellationToken).ConfigureAwait(false);

        if (!settled && isSameSession())
        {
            // The same fallback as DisconnectAsync's for a wedged holder: see
            // MarkDisconnectedWithoutTeardown.
            _callerWantsDisconnected = true;
            _reconnect.Supersede();
            MarkDisconnectedWithoutTeardown(DeviceState.Disconnected);
        }
    }

    private async Task DisconnectCoreUnsynchronizedAsync(
        DeviceState finalState,
        CancellationToken cancellationToken)
    {
        if (!BeginTeardown())
        {
            return;
        }

        var lockAcquired = await AcquireTextExchangeLockForTeardownAsync(cancellationToken)
            .ConfigureAwait(false);

        try
        {
            // StopSafely joins the reader/writer threads with a bounded timeout, and closing a
            // serial port whose device has gone away can stall: neither belongs on a UI thread,
            // so the whole teardown runs on the thread pool. The ConfigureAwait(false) below
            // keeps the transport close and the finally block there too.
            await Task.Run(StopMessagePumps, CancellationToken.None).ConfigureAwait(false);

            if (_transport != null)
            {
                await _transport.DisconnectAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            FinishDisconnect(lockAcquired, finalState);
        }
    }

    /// <summary>
    /// Best-effort coordination with <c>ExecuteTextCommandAsync</c> before teardown: acquire
    /// the lock so the transport is not torn out from under an in-flight text exchange. The
    /// lock IS released by <see cref="FinishDisconnect"/> when acquired (so a future
    /// <see cref="Connect"/> followed by <c>ExecuteTextCommandAsync</c> isn't blocked); a stuck
    /// exchange that holds past the timeout drops to the shutting-down validation
    /// path inside the exchange.
    /// </summary>
    /// <returns><c>true</c> when the lock was acquired and must be released after teardown.</returns>
    private bool AcquireTextExchangeLockForTeardown() =>
        _operations.TryAcquireForTeardown(TextExchangeTeardownWait);

    /// <inheritdoc cref="AcquireTextExchangeLockForTeardown"/>
    /// <param name="cancellationToken">
    /// Shortens the wait. A cancellation is swallowed rather than propagated: teardown must
    /// still run, and the in-flight exchange sees the teardown and bails out
    /// on its own — the same outcome as letting the wait time out.
    /// </param>
    private Task<bool> AcquireTextExchangeLockForTeardownAsync(CancellationToken cancellationToken) =>
        _operations.TryAcquireForTeardownAsync(TextExchangeTeardownWait, cancellationToken);

    /// <summary>
    /// Unsubscribes, disposes (which stops) and drops the message producer/consumer. Shared by
    /// <see cref="Disconnect"/> and <see cref="DisconnectAsync"/>.
    /// </summary>
    private void StopMessagePumps()
    {
        // Unsubscribe from message consumer/producer events
        if (_messageConsumer != null)
        {
            DetachInboundMessages(_messageConsumer);
            _messageConsumer.ErrorOccurred -= OnConsumerErrorOccurred;
        }

        if (_messageProducer != null)
        {
            _messageProducer.SendFailed -= OnMessageSendFailed;
        }

        // Dispose, don't just stop, before dropping the references. These used to be
        // stopped and then abandoned undisposed, on every disconnect and on every
        // reconnect attempt, which tears down the same way.
        //
        // Dispose does the stop itself (StopSafely, with the same default budget), so
        // there is deliberately no separate StopSafely first. StreamMessageConsumer.Dispose
        // joins a running reader through its own StopSafely, and only runs its extra
        // stale-reader join when it finds the consumer already stopped. Stopping here
        // first would put every consumer on that second path: a reader wedged in a read
        // that only the transport close below can release would be joined twice, a
        // second apart, doubling this teardown to two seconds for nothing.
        //
        // Null afterwards so a subsequent Connect() rebuilds them against the
        // transport's current Stream. SerialStreamTransport.Stream returns
        // _serialPort.BaseStream, which is a new instance after Disconnect() →
        // Connect() reopens the port; reusing the old producer/consumer would
        // leave them bound to the previous (disposed) BaseStream and any Send()
        // would silently no-op. Surfaced by PR #200's post-reconnect readiness
        // probe (LAN chip-info returning null on every attempt because Send went
        // to a dead stream).
        //
        // ReleaseResources still disposes whichever instances remain. The abandon
        // path (MarkDisconnectedWithoutTeardown) never reaches here, so those
        // fields stay set for that dispose.
        DisposeMessagePump(ref _messageConsumer);
        _wireParser = null;
        DisposeMessagePump(ref _messageProducer);
        _pumpStream = null;
        _connection = null;

        // The next connect subscribes its reader at once (CompleteConnect), because text replies
        // ride that subscription. Without this, frames arriving between that connect and its
        // InitializeAsync — a reconnect whose board kept streaming, or a Connect() the caller never
        // initializes — would be handled by this session's protocol handler as if they were the
        // new session's, rewriting channels and metadata and raising events nobody asked for yet.
        // Cleared, they are dropped until InitializeAsync builds a fresh handler, which is what
        // happened when the reader was only subscribed by InitializeAsync.
        _protocolHandler = null;
    }

    /// <summary>
    /// Disposes (and so stops) one message pump, then clears the field that held it.
    /// </summary>
    /// <remarks>
    /// The field is cleared even when <see cref="IDisposable.Dispose"/> throws. Leaving it
    /// set would make the next <see cref="CompleteConnect"/> reuse a pump bound to a dead
    /// stream, and an exception here would skip the transport close that follows
    /// <see cref="StopMessagePumps"/>.
    /// </remarks>
    private void DisposeMessagePump<T>(ref T? pump) where T : class, IDisposable
    {
        var instance = pump;
        try
        {
            instance?.Dispose();
        }
        catch (Exception ex)
        {
            RaiseDeviceError(DeviceErrorSource.Unknown, ex);
        }
        finally
        {
            pump = null;
        }
    }

    /// <summary>
    /// Settles the device's reported state after teardown and releases the text-exchange lock
    /// if it was taken. Runs from a <c>finally</c> in both disconnect paths, so the device can
    /// never be left reporting Connected because teardown threw.
    /// </summary>
    /// <param name="lockAcquired">Whether the text-exchange lock was acquired before teardown.</param>
    /// <param name="finalState">
    /// The status to settle on. Parameterized for the reconnect loop, whose teardown between
    /// attempts reports <see cref="DeviceState.Retrying"/> rather than
    /// <see cref="DeviceState.Disconnected"/> — nobody asked for that teardown, and it
    /// must not look to consumers like the session ended on purpose (issue #379).
    /// </param>
    private void FinishDisconnect(bool lockAcquired, DeviceState finalState)
    {
        TryCommitTransition(finalState, out var change);

        try
        {
            // Deferral goes back to its resting state with the session. Both halves — the parked
            // commands and the "an operation owns the device" flag — or the next session defers
            // into a backlog nobody will drain and loses messages silently.
            _operations.ResetDeferralState();
            if (lockAcquired)
            {
                _operations.ReleaseAfterTeardown();
            }
        }
        finally
        {
            // Last, with nothing after it: a handler may connect from inside this event and
            // initialize the new session, which needs the state above settled and must not be
            // written over.
            Announce(change);
        }
    }

    /// <summary>
    /// Sends a message to the device.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Fire-and-forget, and safe to call from any thread: the message is handed to a background
    /// queue and this returns before the write happens, so delivery is not guaranteed. See
    /// <see cref="SendFailed"/> for the only signal that a specific message was not delivered.
    /// </para>
    /// <para>
    /// If another thread is inside <see cref="RunExclusiveAsync{TResult}"/> or a text query when
    /// this is called, the message is held back and sent, in order, as soon as that finishes
    /// (issue #342). This call still does not block — it returns as immediately as it always
    /// has — but the message can reach the device later than it used to. That is the point: a
    /// command written while a text query owns the stream gets its reply mixed into that
    /// query's answer.
    /// </para>
    /// <para>
    /// That held-back backlog is capped at <see cref="DefaultMaximumDeferredSends"/> messages, and
    /// overflows by discarding the <b>oldest</b> of them — so sending continuously through a
    /// long exclusive operation (an SD card download may run for thirty minutes) costs bounded
    /// memory and replays a bounded burst afterwards, keeping the most recent commands rather
    /// than the most stale. Discards are counted by <see cref="DroppedDeferredSendCount"/>.
    /// Nothing is dropped while the device is idle, and nothing is dropped for a backlog under
    /// the cap.
    /// </para>
    /// </remarks>
    /// <typeparam name="T">The type of the message data payload.</typeparam>
    /// <param name="message">The message to send to the device.</param>
    /// <exception cref="DeviceNotConnectedException">
    /// Thrown when the device is not connected. Also thrown, with
    /// <see cref="DeviceNotConnectedException.IsShuttingDown"/> set, when a disconnect, dispose
    /// or auto-reconnect on another thread tears the send path down after this call has passed
    /// its connectivity guard — an ordinary race a long-lived sender should expect, not a defect.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the device is connected but has no transport or stream to send on
    /// (a derived class built with <see cref="DaqifiDevice(string)"/>).
    /// </exception>
    public virtual void Send<T>(IOutboundMessage<T> message) => SendOrHoldBack(message, null);

    /// <summary>
    /// The body of <see cref="Send{T}"/>.
    /// </summary>
    /// <param name="message">The message to send.</param>
    /// <param name="tracked">Hears what becomes of the message.</param>
    /// <returns><c>true</c> when the message was held back; <c>false</c> when it went out.</returns>
    private protected bool SendOrHoldBack<T>(IOutboundMessage<T> message, ITrackedSend? tracked)
    {
        EnsureConnected();
        ThrowIfInitializationOvertaken();

        // Checked before the message can be parked. A null used to fail loudly at the producer;
        // deferred, it would instead fail on a background flush where the exception is logged
        // and dropped, turning a caller's bug into a silently missing command.
        ArgumentNullException.ThrowIfNull(message);

        // Remember what a running exchange sent last, so the engine can recognise the reply that
        // ends it (issue #667 item 4). Guarded by the in-exchange flag, which is AsyncLocal: a
        // send from any other flow — including one being parked by TryDeferSend just below —
        // reads false there and so cannot overwrite the running exchange's last command.
        if (_isInsideTextExchange.Value && message is IOutboundMessage<string> textCommand)
        {
            _lastExchangeTextCommand = textCommand.Data;
        }

        // An initialization's command goes to its own connection's producer whatever happens from
        // here on, and also when it is held back and replayed later (issue #1246).
        var producer = RunningInitialization?.Producer;
        if (_operations.TryDeferSend(message, tracked, producer == null ? null : () => SendNow(message, producer)))
        {
            return true;
        }

        if (tracked == null)
        {
            SendNow(message, producer);
        }
        else
        {
            tracked.GoOut(() => SendNow(message, producer));
        }

        return false;
    }

    /// <summary>
    /// Whether what this flow sends goes straight out, because it owns the device for an operation
    /// and so is what other flows' sends are held back behind.
    /// </summary>
    internal bool SendsAreNeverHeldBack => _operations.OwnsCurrentSession;

    /// <summary>
    /// Whether what this flow sends would be held back right now.
    /// </summary>
    internal bool SendsAreHeldBack => _operations.WouldDeferSend;

    /// <summary>
    /// The last text command a running text exchange enqueued, or <c>null</c> outside one and
    /// before the first send of each.
    /// </summary>
    /// <remarks>
    /// Written only by the exchange's own flow (see <see cref="Send{T}"/>) and read only by
    /// <see cref="ITextExchangeHost.IsExchangeTerminatorReply"/> on that same flow, but the two
    /// sit either side of the awaits the setup action may contain, so the read can land on a
    /// different thread-pool thread than the write. <c>volatile</c> for that hop; no lock,
    /// because the seam that reads it is documented as taking none.
    /// </remarks>
    private volatile string? _lastExchangeTextCommand;

    /// <summary>
    /// Serializes writes on the producer-less path, where <see cref="Send{T}"/> writes to the
    /// stream on the caller's own thread. Two threads writing a stream concurrently is the one
    /// place SCPI bytes really can interleave mid-command; the queued path is already safe
    /// because a single producer thread does every write.
    /// </summary>
    private readonly Lock _directWriteGate = new();

    /// <summary>
    /// Timestamp on <see cref="_timeProvider"/> of the last message <see cref="SendNow{T}"/> put on
    /// its way to the device, or 0 before the first.
    /// </summary>
    private long _lastSendTimestamp;

    /// <summary>
    /// Timestamp on <see cref="Clock"/> of the last message sent to the device, or 0 before the
    /// first. Read by the console keep-alive (issue #1105) to tell how long the link has been quiet.
    /// </summary>
    internal long LastSendTimestamp => Volatile.Read(ref _lastSendTimestamp);

    /// <summary>
    /// Puts a message on its way to the device immediately — the body <see cref="Send{T}"/> runs
    /// once it knows nothing else owns the device, and the body a deferred send is replayed
    /// through afterwards.
    /// </summary>
    /// <param name="message">The message to send.</param>
    /// <param name="boundProducer">
    /// The producer a text command has to go out on; <c>null</c> for the current connection's.
    /// </param>
    private void SendNow<T>(IOutboundMessage<T> message, IMessageProducer<string>? boundProducer = null)
    {
        // The console keep-alive measures the link's quiet from here (issue #1105). Stamped before
        // the write, so a write that throws still counts: something was attempted on the link.
        Volatile.Write(ref _lastSendTimestamp, _timeProvider.GetTimestamp());

        // Snapshotted once, for the reason TextExchangeEngine.SuspendInboundConsumer snapshots
        // the consumer: the field behind it is mutable and teardown nulls it
        // (StopMessagePumps) from another thread, under no lock this path takes. Null-checking
        // the field and then dereferencing it reads it twice, and a teardown landing between
        // the two reads throws NullReferenceException out of a public API. The window is not
        // limited to a user-initiated Disconnect() — every auto-reconnect attempt goes through
        // DisconnectCore(Retrying) and nulls the field the same way (issue #497).
        var producer = boundProducer ?? _messageProducer;

        // Use the queued message producer when available and the message is string-based;
        // this is the common path (SCPI text commands).
        if (producer != null && message is IOutboundMessage<string> stringMessage)
        {
            SendViaProducer(producer, stringMessage);
            return;
        }

        // Non-string payloads (or a string payload with no producer) bypass the queue and
        // write directly to the underlying stream, since IOutboundMessage<T> already knows
        // how to serialize itself regardless of T.
        var stream = _transport?.Stream ?? _directStream;
        if (stream == null)
        {
            throw new InvalidOperationException(
                "This device has no transport or stream to send on. Use a constructor that accepts a Stream or IStreamTransport.");
        }

        var bytes = message.GetBytes();

        // The queued path gets its mutual exclusion from having exactly one writer thread; this
        // path has none, and two callers writing at once is the one case where SCPI bytes can
        // genuinely interleave mid-command. The lock is a leaf — nothing is acquired underneath
        // it — so it cannot participate in a cycle.
        lock (_directWriteGate)
        {
            stream.Write(bytes, 0, bytes.Length);
        }
    }

    /// <summary>
    /// Hands a message to the queued producer, reporting a producer that teardown has already
    /// stopped or disposed as the same typed failure every other guard on this device reports.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Snapshotting the field closes the null-dereference half of the disconnect race; this
    /// closes the other half. Winning the snapshot only means the reference was still there —
    /// teardown can have stopped or disposed that very instance a moment later, and the send
    /// then fails inside the producer. Untranslated, callers would see a bare
    /// <see cref="InvalidOperationException"/> whose message names an internal lifecycle method
    /// ("Call Start() first"), or an <see cref="ObjectDisposedException"/> naming an internal
    /// type — both indistinguishable, without matching on message text, from a genuine
    /// application defect. That is exactly the distinction
    /// <see cref="DeviceNotConnectedException"/> was introduced to make (#395), so this reports
    /// the ordinary, expected condition it is, with
    /// <see cref="DeviceNotConnectedException.IsShuttingDown"/> set.
    /// </para>
    /// <para>
    /// The original is kept as <see cref="Exception.InnerException"/> so the race stays
    /// diagnosable, and a <see cref="DeviceNotConnectedException"/> from the producer itself is
    /// let through unwrapped — it already says what this would say.
    /// </para>
    /// <para>
    /// Internal rather than private so the translation can be tested against a producer that
    /// throws on demand. Hitting these branches through the public API means winning a race
    /// against teardown, which no test can schedule reliably; the stress test that exercises the
    /// real race can only assert the negative (no untyped exception escaped).
    /// </para>
    /// </remarks>
    internal static void SendViaProducer(IMessageProducer<string> producer, IOutboundMessage<string> message)
    {
        try
        {
            producer.Send(message);
        }
        catch (DeviceNotConnectedException)
        {
            // Already the failure this method would translate to. Rethrown unchanged so the
            // producer's own wording and IsShuttingDown value survive.
            throw;
        }
        catch (ObjectDisposedException ex)
        {
            // Checked before InvalidOperationException: ObjectDisposedException derives from it,
            // so the broader filter below would otherwise swallow this case first.
            throw new DeviceNotConnectedException(
                "The message could not be sent because the device's message producer has been "
                + "disposed; a disconnect or dispose completed while this send was in flight.",
                ex,
                isShuttingDown: true);
        }
        catch (InvalidOperationException ex)
        {
            throw new DeviceNotConnectedException(
                "The message could not be sent because the device's message producer is no "
                + "longer running; a disconnect or reconnect is in flight.",
                ex,
                isShuttingDown: true);
        }
    }

    /// <summary>
    /// Takes exclusive use of the device and hands the transport stream to <paramref name="rawAction"/>
    /// for raw byte access, with the device's reader stopped for the duration. Everything is
    /// restored when the action completes, however it completes.
    /// </summary>
    /// <remarks>
    /// Runs under the same operation lock as <see cref="RunExclusiveAsync{TResult}"/> and the
    /// text exchange, so a text query from another thread waits for the capture and a
    /// <see cref="Send{T}"/> from another thread is deferred and replayed afterwards (#493).
    /// Reentrant on the flow that already holds the lock. Captures can be long — an SD
    /// download's budget is 30 minutes — so pass a cancellation token if the caller cannot wait
    /// that long for the lock.
    /// </remarks>
    /// <param name="rawAction">
    /// An async function that receives the transport stream and performs raw I/O.
    /// The device's reader will not read from the stream while this action is executing.
    /// </param>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected, disconnecting or disposed.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the device has no transport-based connection.</exception>
    protected virtual Task ExecuteRawCaptureAsync(
        Func<Stream, CancellationToken, Task> rawAction,
        CancellationToken cancellationToken = default)
    {
        return _textExchange.ExecuteRawCaptureAsync(rawAction, cancellationToken);
    }

    /// <summary>
    /// Executes a text-based command by switching the device's reader from protobuf frames to
    /// reply lines, collecting the lines the device sends, then switching it back.
    /// </summary>
    /// <remarks>
    /// The reader is not stopped: the one that has run since connect frames the reply as lines
    /// for the duration and goes back to protobuf afterwards (issue #900). Protobuf frames that
    /// arrive meanwhile are not decoded — a binary frame read as text is lost to the stream — so
    /// an exchange during an active stream still costs that stream its frames for the exchange's
    /// duration, and the stream frames can reach the reply as unreadable lines.
    /// </remarks>
    /// <param name="setupAction">An action that sends SCPI commands to the device while the reader frames text.</param>
    /// <param name="responseTimeout">How long to wait for the first text response after sending commands. <c>null</c> means one second.</param>
    /// <param name="completionTimeout">How long the device must be quiet after the first response before the response is considered complete. <c>null</c> means 250 ms.</param>
    /// <param name="prepareAsync">
    /// Optional phase that puts the device into the state the commands require, for callers that
    /// need one — the SD card operations use it to switch the shared SPI bus over to the card and
    /// wait for the firmware to settle.
    /// <para>
    /// It runs inside the device-wide text-exchange lock, so no competing exchange can interleave
    /// between it and <paramref name="setupAction"/> and undo what it established. It also runs
    /// before the reader is switched to text, and therefore before the stale-line boundary below: a settle
    /// wait placed inside <paramref name="setupAction"/> would widen that boundary into a window
    /// where a late reply to an earlier command could be captured as part of this response
    /// (#396). Anything the device emits in reply to it is still framed as protobuf, exactly as
    /// it did before this exchange began.
    /// </para>
    /// </param>
    /// <param name="finalizeAsync">
    /// Optional phase that undoes what <paramref name="prepareAsync"/> established — the SD card
    /// operations use it to hand the shared SPI bus back to the LAN interface.
    /// <para>
    /// It is the mirror of the prepare phase and runs under the <b>same</b> lock acquisition, so
    /// nothing can interleave between this exchange's commands and the state it restores (#407).
    /// It runs after the reader has been switched back to protobuf, mirroring the prepare phase
    /// running before the consumer was swapped out.
    /// </para>
    /// <para>
    /// It runs whether the exchange succeeds or fails, so the device is never left in the
    /// prepared state. It takes no cancellation token on purpose: it is cleanup, and a cancelled
    /// or timed-out exchange still has to put the device back. Keep it short and non-blocking —
    /// it holds the lock while it runs.
    /// </para>
    /// <para>
    /// If the exchange failed and the finalize phase then fails too, the finalize failure is
    /// logged and dropped and the exchange's original failure is what the caller sees — a
    /// cleanup failure must never hide the failure that caused the cleanup. If the exchange
    /// succeeded, a finalize failure is the only failure there is, and it propagates.
    /// </para>
    /// </param>
    /// <param name="keepBlankLines">
    /// When <c>true</c>, blank lines are returned instead of filtered out. Only the system-log
    /// read wants this: <c>SYSTem:LOG?</c> terminates its dump with a blank line
    /// unconditionally, so seeing it is what separates "the device answered and its log is
    /// empty" from "the device never answered" (issue #543). Every other caller parses content
    /// and has never seen a blank line, so the default is <c>false</c>.
    /// </param>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>
    /// A list of text lines received from the device. Lines that were already in flight when the
    /// exchange opened — late replies to earlier commands — are excluded: only what arrived once
    /// <paramref name="setupAction"/> had begun sending is returned.
    /// </returns>
    /// <exception cref="DeviceNotConnectedException">
    /// Thrown when the device is not connected, or — with
    /// <see cref="DeviceNotConnectedException.IsShuttingDown"/> set — when the device is
    /// disposed, disposing, or disconnecting.
    /// </exception>
    /// <exception cref="InvalidOperationException">Thrown when the device has no transport-based connection.</exception>
    /// <exception cref="TransportNotConnectedException">Thrown when the underlying transport has dropped.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A timeout is not positive, or is longer than <see cref="int.MaxValue"/> milliseconds.</exception>
    // prepareAsync and finalizeAsync are parameters on this seam rather than separate virtual
    // methods deliberately: a parallel method would be bypassed silently by any subclass that
    // overrides only this one, which for an instrumented device or a test double means the
    // override quietly stops intercepting SD operations with nothing to indicate it.
    protected virtual Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
        Action setupAction,
        TimeSpan? responseTimeout = null,
        TimeSpan? completionTimeout = null,
        Func<CancellationToken, Task>? prepareAsync = null,
        Func<Task>? finalizeAsync = null,
        bool keepBlankLines = false,
        CancellationToken cancellationToken = default)
    {
        return ExecuteTextCommandCoreAsync(
            prepareAsync,
            finalizeAsync,
            _ => { setupAction(); return Task.CompletedTask; },
            responseTimeout,
            completionTimeout,
            keepBlankLines,
            cancellationToken);
    }

    /// <summary>
    /// Async overload of <see cref="ExecuteTextCommandAsync(Action, TimeSpan?, TimeSpan?, Func{CancellationToken, Task}, Func{Task}, bool, CancellationToken)"/>
    /// that accepts an async setup action so callers can <c>await</c> cancellable operations
    /// (e.g. <see cref="Task.Delay(int, CancellationToken)"/>) between SCPI commands without
    /// blocking the thread-pool thread.
    /// </summary>
    /// <param name="setupActionAsync">An async function that sends SCPI commands to the device while the reader frames text. Receives the operation's cancellation token.</param>
    /// <param name="responseTimeout">How long to wait for the first text response after sending commands. <c>null</c> means one second.</param>
    /// <param name="completionTimeout">How long the device must be quiet after the first response before the response is considered complete. <c>null</c> means 250 ms.</param>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>A list of text lines received from the device.</returns>
    /// <exception cref="DeviceNotConnectedException">
    /// Thrown when the device is not connected, or — with
    /// <see cref="DeviceNotConnectedException.IsShuttingDown"/> set — when the device is
    /// disposed, disposing, or disconnecting.
    /// </exception>
    /// <exception cref="InvalidOperationException">Thrown when the device has no transport-based connection.</exception>
    /// <exception cref="TransportNotConnectedException">Thrown when the underlying transport has dropped.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A timeout is not positive, or is longer than <see cref="int.MaxValue"/> milliseconds.</exception>
    protected virtual Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
        Func<CancellationToken, Task> setupActionAsync,
        TimeSpan? responseTimeout,
        TimeSpan? completionTimeout,
        CancellationToken cancellationToken)
    {
        return ExecuteTextCommandCoreAsync(
            prepareAsync: null,
            finalizeAsync: null,
            setupActionAsync,
            responseTimeout,
            completionTimeout,
            keepBlankLines: false,
            cancellationToken);
    }

    /// <summary>
    /// The first-reply wait of a text exchange that does not set its own, which is every
    /// <see cref="DrainErrorQueueAsync"/> read. Internal so a retry budget built on those reads
    /// can be checked against it (#1162).
    /// </summary>
    internal static readonly TimeSpan DefaultTextResponseTimeout = TimeSpan.FromSeconds(1);

    /// <summary>The inactivity window that ends a text exchange that does not set its own.</summary>
    internal static readonly TimeSpan DefaultTextCompletionTimeout = TimeSpan.FromMilliseconds(250);

    private Task<IReadOnlyList<string>> ExecuteTextCommandCoreAsync(
        Func<CancellationToken, Task>? prepareAsync,
        Func<Task>? finalizeAsync,
        Func<CancellationToken, Task> setupActionAsync,
        TimeSpan? responseTimeout,
        TimeSpan? completionTimeout,
        bool keepBlankLines,
        CancellationToken cancellationToken)
    {
        // Before the engine waits for the operation lock, which by now may be the next session's.
        ThrowIfInitializationOvertaken();

        return _textExchange.ExecuteAsync(
            prepareAsync,
            finalizeAsync,
            setupActionAsync,
            responseTimeout ?? DefaultTextResponseTimeout,
            completionTimeout ?? DefaultTextCompletionTimeout,
            keepBlankLines,
            cancellationToken);
    }

    /// <summary>
    /// The text (SCPI) exchange primitive and the raw-capture swap it shares its consumer
    /// handling with, extracted so this class delegates rather than hosts them (issue #344).
    /// </summary>
    private readonly TextExchangeEngine _textExchange;

    #region ITextExchangeHost — the engine's view of this device

    /// <inheritdoc />
    bool ITextExchangeHost.IsConnected => IsConnected;

    /// <inheritdoc />
    bool ITextExchangeHost.IsShuttingDown => _state is DeviceState.Disposed or DeviceState.Disconnecting;

    /// <inheritdoc />
    IStreamTransport? ITextExchangeHost.Transport => _transport;

    /// <inheritdoc />
    /// <remarks>
    /// Only a serial transport has a port, so a device on TCP or on a bare
    /// <see cref="System.IO.Stream"/> answers <c>null</c>.
    /// </remarks>
    string? ISerialPortNamed.SerialPortName => (_transport as SerialStreamTransport)?.PortName;

    /// <inheritdoc />
    /// <remarks>
    /// Reads the reply the way <see cref="DrainErrorQueueUntilEmptyAsync"/> does: the last line of
    /// the <c>&lt;code&gt;,"&lt;message&gt;"</c> shape, so an echo or a stray line before the reply
    /// is not taken for it.
    /// </remarks>
    async Task<int?> IErrorQueueReader.ReadErrorCodeAsync(TimeSpan responseTimeout, CancellationToken cancellationToken)
    {
        var lines = await ExecuteTextCommandAsync(
            () => Send(ScpiMessageProducer.GetSystemError),
            responseTimeout: responseTimeout,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var reply = lines.LastOrDefault(ScpiResponseClassifier.IsSystemErrorReplyLine)?.Trim();
        return reply != null && ScpiResponseClassifier.TryParseSystemErrorReplyCode(reply, out var code)
            ? code
            : null;
    }

    /// <inheritdoc />
    IMessageConsumer<WireMessage>? ITextExchangeHost.MessageConsumer => _messageConsumer;

    /// <inheritdoc />
    void ITextExchangeHost.ReportReaderRestartFailure(Exception error)
        => RaiseDeviceError(DeviceErrorSource.MessageConsumer, error);

    /// <inheritdoc />
    /// <remarks>Detaches first, so attaching twice still leaves exactly one subscription.</remarks>
    void ITextExchangeHost.AttachInboundHandler(IMessageConsumer<WireMessage> consumer)
    {
        DetachInboundMessages(consumer);
        AttachInboundMessages(consumer);
    }

    /// <inheritdoc />
    void ITextExchangeHost.DetachInboundHandler(IMessageConsumer<WireMessage> consumer) =>
        DetachInboundMessages(consumer);

    /// <inheritdoc />
    /// <remarks>
    /// The consumer and parser are snapshotted once: teardown nulls both fields, and the
    /// exchange's lock does not exclude a teardown that has given up waiting for it.
    /// </remarks>
    async Task<IDisposable> ITextExchangeHost.BeginTextCaptureAsync(Action<string> onLine, Action onLineProgress, CancellationToken cancellationToken)
    {
        var consumer = _messageConsumer as StreamMessageConsumer<WireMessage>;
        var parser = _wireParser;

        // After the reads, so that what was read is this initialization's own reader and the next
        // session's is never switched to text for it (issue #1246).
        ThrowIfInitializationOvertaken();

        if (consumer == null || parser == null)
        {
            // A teardown that gave up waiting for the exchange's lock nulls both. Report that as
            // the shutdown it is, not as a device that never had a reader.
            if (_state is DeviceState.Disposed or DeviceState.Disconnecting or DeviceState.Disconnected)
            {
                throw new DeviceNotConnectedException(
                    "ExecuteTextCommandAsync cannot run because the device's connection was torn down.",
                    isShuttingDown: true);
            }

            throw new InvalidOperationException(
                "ExecuteTextCommandAsync requires the device's message reader, and this device has none.");
        }

        // A no-op on a running reader, which is every reader except one a raw capture could
        // not restart because its stream was stuck. Asking here either revives that reader or
        // throws ConsumerThreadNotExitedException, so an exchange on a stuck stream fails saying
        // so instead of reporting silence.
        try
        {
            consumer.Start();
        }
        catch (ObjectDisposedException ex)
        {
            throw new DeviceNotConnectedException(
                "ExecuteTextCommandAsync cannot run because the device's connection was torn down.",
                ex,
                isShuttingDown: true);
        }

        var capture = new TextReplyCapture(onLine, onLineProgress);
        consumer.Reframe(() => parser.Capture = capture);
        var scope = new TextCaptureScope(consumer, parser, capture);

        // The reframe falls between two parses, but the reader may still be handing the last
        // protobuf batch to subscribers, and it reads nothing new until they return. The exchange
        // times its stale-line window from when this returns, so a slow subscriber would otherwise
        // stretch a late reply that arrived before the window into it, and the exchange would take
        // it for its own answer (#396). The swap this replaced waited for the same thing by
        // joining the reader, for up to the same second — synchronously; this does not block.
        try
        {
            await consumer.WaitForDispatchToFinishAsync(TimeSpan.FromSeconds(1), cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // The capture is installed; a cancelled wait must not leave the reader framing text.
            scope.Dispose();
            throw;
        }

        return scope;
    }

    /// <summary>
    /// Ends a <see cref="ITextExchangeHost.BeginTextCaptureAsync"/>: puts the reader back on protobuf
    /// and stops delivering lines to the exchange.
    /// </summary>
    private sealed class TextCaptureScope : IDisposable
    {
        private readonly StreamMessageConsumer<WireMessage> _consumer;
        private readonly DeviceWireParser _parser;
        private readonly TextReplyCapture _capture;

        internal TextCaptureScope(
            StreamMessageConsumer<WireMessage> consumer,
            DeviceWireParser parser,
            TextReplyCapture capture)
        {
            _consumer = consumer;
            _parser = parser;
            _capture = capture;
        }

        /// <summary>
        /// Idempotent and never throws: it runs from the exchange's <c>finally</c>.
        /// </summary>
        public void Dispose()
        {
            // Reframed first, so nothing more is framed as this exchange's text; then closed, so
            // a line framed before the switch and not yet handed over is dropped — the exchange
            // has finished listening. Only this capture is removed: if it is no longer the one
            // installed, the reader is someone else's and is left alone.
            _consumer.Reframe(() =>
            {
                if (ReferenceEquals(_parser.Capture, _capture))
                {
                    _parser.Capture = null;
                }
            });
            _capture.Close();
        }
    }

    /// <inheritdoc />
    bool ITextExchangeHost.HoldsOperationLock => _operations.HoldsOperationLock;

    /// <inheritdoc />
    Task ITextExchangeHost.WaitForOperationLockAsync(CancellationToken cancellationToken) =>
        _operations.WaitForOperationLockAsync(cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// Forwarded synchronously, and must stay that way: the <see cref="AsyncLocal{T}"/> write it
    /// performs flows forward from whichever frame performs it. A plain synchronous call chain
    /// keeps it in the engine's own frame; behind an <c>await</c> it would land in a frame
    /// nobody reads and the exchange would stop recognising its own ownership.
    /// </remarks>
    void ITextExchangeHost.EnterOperationLockOwnership() => _operations.EnterOperationLockOwnership();

    /// <inheritdoc />
    /// <remarks>Synchronous for the same reason as <see cref="ITextExchangeHost.EnterOperationLockOwnership"/>.</remarks>
    void ITextExchangeHost.ExitOperationLockOwnership() => _operations.ExitOperationLockOwnership();

    /// <inheritdoc />
    /// <remarks>
    /// The setter is synchronous for the same reason as
    /// <see cref="ITextExchangeHost.EnterOperationLockOwnership"/>: the re-entrancy guard only
    /// works if the flag reaches the callbacks the engine invokes.
    /// </remarks>
    bool ITextExchangeHost.IsInsideTextExchange
    {
        get => _isInsideTextExchange.Value;
        set
        {
            // The engine raises this flag exactly once at the start of each exchange and each
            // raw capture, which is also the moment command tracking has to start over: without
            // the reset, an exchange whose setup action sends nothing at all would inherit the
            // previous exchange's last command and could be ended by a reply to a query it
            // never sent.
            if (value)
            {
                _lastExchangeTextCommand = null;
            }

            _isInsideTextExchange.Value = value;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// <c>*IDN?</c> terminates the identity check of <see cref="ReadIdentificationAsync"/>: that is
    /// all the exchange asks, and a late reply to an earlier one says the same thing.
    /// </para>
    /// <para>
    /// Every other exchange has one query that ends it: <c>SYSTem:ERRor?</c>. Three call sites send it last for
    /// exactly this purpose — the connect-time init (#667 item 2), the SD directory listing
    /// (#396) and the confirming administration commands — but only the init exchange opts into
    /// finishing early on it, via <see cref="EnableTerminatorShortCircuit"/>. The other two are
    /// deliberately left on their completion windows; see that method for why.
    /// </para>
    /// <para>
    /// The other two halves are load-bearing too. The command check keeps an exchange that never
    /// asked from being ended by an error reply the device volunteered on its own, and the shape
    /// check is the bare <c>-200,"Execution error"</c> form the query answers with — deliberately
    /// not <see cref="ScpiResponseClassifier.IsScpiErrorLine"/>, which matches the
    /// <c>**ERROR:</c> form a device volunteers alongside a command's output and would fire on a
    /// complaint that is not this exchange's terminator at all.
    /// </para>
    /// </remarks>
    bool ITextExchangeHost.IsExchangeTerminatorReply(string line)
    {
        if (!_terminatorShortCircuitEnabled.Value)
        {
            return false;
        }

        var lastCommand = _lastExchangeTextCommand;
        if (string.Equals(lastCommand, ScpiMessageProducer.GetDeviceIdentity.Data, StringComparison.Ordinal))
        {
            return IdentificationReply.TryRead(line) != null;
        }

        return string.Equals(lastCommand, ScpiMessageProducer.GetSystemError.Data, StringComparison.Ordinal)
               && ScpiResponseClassifier.IsSystemErrorReplyLine(line);
    }

    /// <summary>
    /// Whether the exchange running on this flow may finish as soon as its terminator reply
    /// arrives, rather than waiting out its completion window.
    /// </summary>
    /// <remarks>
    /// <see cref="AsyncLocal{T}"/> so the opt-in reaches the engine and its wait loop — which run
    /// as callees of the flow that sets it — without leaking to an exchange another thread is
    /// running at the same time. The direction matters: an AsyncLocal write flows forward to
    /// callees but never back to the caller, and callees are exactly who has to see this. That is
    /// the opposite of <see cref="_lastExchangeTextCommand"/>, which is written by a callee (a
    /// <see cref="Send{T}"/> inside the setup action) and so cannot be one.
    /// </remarks>
    private readonly AsyncLocal<bool> _terminatorShortCircuitEnabled = new();

    /// <summary>
    /// Lets the exchange started on this flow end as soon as its <c>SYSTem:ERRor?</c> reply
    /// arrives. Dispose the returned scope to put it back.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Opt-in rather than always-on because the terminator cannot be proven to be <i>ours</i>. A
    /// reply to an earlier, timed-out exchange that the device only emits once this exchange has
    /// begun sending passes every boundary the engine has, and finishing on it truncates the
    /// response. Where the response is a directory listing, the caller then caches a partial or
    /// empty one and answers "is my file on the card?" from it — silently, because a listing cut
    /// short before its end-of-listing marker reads as <c>Unterminated</c>, which is explicitly
    /// not an error. That is the failure #396 exists to prevent, and it is not worth a second
    /// off a listing.
    /// </para>
    /// <para>
    /// The connect-time init exchange is the one place that hazard does not apply. It is the
    /// first exchange on a freshly opened transport, so there is no earlier exchange of this
    /// session to have left a reply in flight; a previous session's leftovers are what the
    /// consumer settle and the stale-line boundary already cover; and its retry only runs once a
    /// reply has been read, so the retry cannot inherit one either.
    /// </para>
    /// <para>
    /// Widening this to the SD listing or the confirming commands needs the terminator tied to
    /// the query that asked for it — a correlation SCPI does not offer — or a caller that can
    /// detect a truncated response and re-run it on the full window. Neither is in scope here.
    /// </para>
    /// </remarks>
    internal IDisposable EnableTerminatorShortCircuit()
    {
        _terminatorShortCircuitEnabled.Value = true;
        return new TerminatorShortCircuitScope(this);
    }

    private sealed class TerminatorShortCircuitScope : IDisposable
    {
        private readonly DaqifiDevice _device;

        internal TerminatorShortCircuitScope(DaqifiDevice device) => _device = device;

        public void Dispose() => _device._terminatorShortCircuitEnabled.Value = false;
    }

    /// <inheritdoc />
    Task ITextExchangeHost.DrainOutboundQueueAsync(CancellationToken cancellationToken) =>
        _operations.DrainOutboundQueueAsync(cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// The producer is snapshotted once, like every other read of this field off the lock:
    /// teardown nulls it from another thread, so null-checking the field and then dereferencing
    /// it would read it twice. A null answer is the honest one on a device with no producer —
    /// nothing it sends goes through one — and the engine has a branch for it.
    /// </remarks>
    OutboundWriterSample? ITextExchangeHost.SampleOutboundWriter()
    {
        var producer = _messageProducer;

        // Read first, so a write that begins between the two reads is reported as "not started
        // yet, work outstanding" rather than the reverse. That direction is the safe one: it
        // describes the instant the sample was asked for.
        var startedWrites = producer?.StartedWriteCount;

        return startedWrites.HasValue
            ? new OutboundWriterSample(startedWrites.Value, !producer!.IsIdle)
            : null;
    }

    /// <inheritdoc />
    ILogger ITextExchangeHost.Logger => _logger;

    /// <inheritdoc />
    TimeProvider ITextExchangeHost.TimeProvider => _timeProvider;

    /// <inheritdoc />
    void ITextExchangeHost.OnStaleLineBoundaryCaptured() => OnStaleLineBoundaryCaptured();

    /// <summary>
    /// A no-op on the real device. Overridable for tests, mirroring <see cref="MaxDeferredSends"/> —
    /// see <see cref="ITextExchangeHost.OnStaleLineBoundaryCaptured"/> for why this seam exists.
    /// </summary>
    internal virtual void OnStaleLineBoundaryCaptured()
    {
    }

    /// <inheritdoc />
    void ITextExchangeHost.OnSendBoundaryCaptured() => OnSendBoundaryCaptured();

    /// <summary>
    /// A no-op on the real device. Overridable for tests, mirroring
    /// <see cref="OnStaleLineBoundaryCaptured"/> — see
    /// <see cref="ITextExchangeHost.OnSendBoundaryCaptured"/> for why this seam exists.
    /// </summary>
    internal virtual void OnSendBoundaryCaptured()
    {
    }

    /// <inheritdoc />
    void ITextExchangeHost.OnReplyWaitCompleted(bool sawResponse) => OnReplyWaitCompleted(sawResponse);

    /// <summary>
    /// A no-op on the real device. Overridable for tests, mirroring
    /// <see cref="OnSendBoundaryCaptured"/> — see
    /// <see cref="ITextExchangeHost.OnReplyWaitCompleted"/> for why this seam exists.
    /// </summary>
    internal virtual void OnReplyWaitCompleted(bool sawResponse)
    {
    }

    #endregion

    #region IOperationSerializationHost — the serializer's view of this device

    /// <inheritdoc />
    ILogger IOperationSerializationHost.Logger => _logger;

    /// <inheritdoc />
    TimeProvider IOperationSerializationHost.TimeProvider => _timeProvider;

    /// <inheritdoc />
    int IOperationSerializationHost.MaxDeferredSends => MaxDeferredSends;

    /// <inheritdoc />
    TimeSpan IOperationSerializationHost.OutboundDrainWait => OutboundDrainWait;

    /// <inheritdoc />
    IMessageProducer<string>? IOperationSerializationHost.MessageProducer => _messageProducer;

    /// <inheritdoc />
    void IOperationSerializationHost.SendNow<T>(IOutboundMessage<T> message) => SendNow(message);

    #endregion

    /// <summary>
    /// Pops <c>SYSTem:ERRor?</c> entries from the device until the queue reports
    /// <c>"No error"</c> and returns the popped entries to the caller.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the queue-inspection counterpart to the inline last-command
    /// error check used elsewhere in the codebase (e.g. <c>ContainsScpiError</c>
    /// in <see cref="DaqifiStreamingDevice"/>): that helper tells you whether
    /// the captured response from a single command contained an error,
    /// while this method tells you what is currently queued on the
    /// device — including stale errors from prior commands or sessions.
    /// </para>
    /// <para>
    /// Ownership of the popped entries is transferred to the caller so
    /// they can log them, surface them in a health-check report, throw
    /// on hardware faults, or discard them if known-stale.
    /// </para>
    /// <para>
    /// Each iteration uses <see cref="ExecuteTextCommandAsync(Action, TimeSpan?, TimeSpan?, Func{CancellationToken, Task}, Func{Task}, bool, CancellationToken)"/>, which
    /// stops decoding protobuf frames for the duration of the text exchange.
    /// Avoid calling this during active streaming or concurrently with
    /// other text commands.
    /// </para>
    /// </remarks>
    /// <param name="maximumIterations">
    /// Safety cap on the number of <c>SYSTem:ERRor?</c> queries. Defaults to 256
    /// — large enough to drain a deeply queued device, small enough that a
    /// runaway loop is bounded. If the cap is reached without seeing
    /// <c>"No error"</c>, a warning is traced and the popped entries
    /// collected so far are returned; callers that want to treat this as a
    /// failure can compare <c>Count</c> to <paramref name="maximumIterations"/>.
    /// </param>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>The list of error strings popped from the queue (empty if the queue was already clean).</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="maximumIterations"/> is not positive.</exception>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the device has no transport-based connection.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    public virtual async Task<IReadOnlyList<string>> DrainErrorQueueAsync(
        int maximumIterations = 256,
        CancellationToken cancellationToken = default)
    {
        var drain = await DrainErrorQueueUntilEmptyAsync(maximumIterations, firstResponseTimeout: null, cancellationToken).ConfigureAwait(false);
        return drain.Entries;
    }

    /// <summary>
    /// <see cref="DrainErrorQueueAsync"/>, also reporting whether the drain read the queue down to
    /// <c>0,"No error"</c> or stopped early.
    /// </summary>
    /// <remarks>
    /// A caller that uses the drain as a boundary needs the difference: when the drain stops on a
    /// missing or unreadable reply, or at its cap, older entries may still be queued, and an entry
    /// read later cannot be pinned on the command sent in between (the SD download, #959).
    /// </remarks>
    /// <param name="maximumIterations">Safety cap on the number of <c>SYSTem:ERRor?</c> queries.</param>
    /// <param name="firstResponseTimeout">
    /// How long to wait for the reply to the first query; <c>null</c> for the usual one second.
    /// A command the device is still running holds the reply back until it finishes: an SD log
    /// start waits up to seconds for the card before it answers anything (issue #1086). The later
    /// queries only pop entries already queued, so they keep the usual wait.
    /// </param>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <param name="beforeEachQuery">
    /// Called ahead of every query; a throw from it ends the drain with that exception. The SD
    /// download passes its connection check, so a connection replaced between two queries never
    /// gets the next one.
    /// </param>
    /// <param name="sendQuery">
    /// Sends each query in place of <see cref="Send{T}"/>; <c>null</c> for <see cref="Send{T}"/>. A
    /// reboot passes a send bound to the connection it started on (owner review on #1172).
    /// </param>
    internal async Task<ErrorQueueDrainResult> DrainErrorQueueUntilEmptyAsync(
        int maximumIterations,
        TimeSpan? firstResponseTimeout,
        CancellationToken cancellationToken,
        Action? beforeEachQuery = null,
        Action<IOutboundMessage<string>>? sendQuery = null)
    {
        if (maximumIterations <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumIterations), maximumIterations, "Must be positive.");

        var popped = new List<string>();
        for (int i = 0; i < maximumIterations; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            beforeEachQuery?.Invoke();

            var lines = await ExecuteTextCommandAsync(
                () =>
                {
                    if (sendQuery != null)
                    {
                        sendQuery(ScpiMessageProducer.GetSystemError);
                    }
                    else
                    {
                        Send(ScpiMessageProducer.GetSystemError);
                    }
                },
                responseTimeout: i == 0 ? firstResponseTimeout : null,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            // The last line of the <code>,"<message>" shape, rather than the first non-blank
            // line. On a device that still has echo on, the first line is the echo of the query
            // itself, and on one that is still sending stream data the lines before the reply
            // can be anything at all. Taking the first of them counted the echo as a queued
            // entry and asked again, so a caller that drains before SYSTem:ECHO -1 — which
            // InitializeAsync does — could spin to maximumIterations against a healthy device.
            // This is the same way the initialization sequence reads the same reply.
            var reply = lines.LastOrDefault(ScpiResponseClassifier.IsSystemErrorReplyLine)?.Trim();
            if (reply == null)
            {
                // No reply of that shape at all means a timeout, an unresponsive device, or
                // noise — not a queued error. Terminate rather than spin to maximumIterations.
                SafeLog(() => _logger.LogDebug("[DrainErrorQueueAsync] No error-queue reply on iteration {Iteration}; terminating after {PoppedCount} popped entries.", i, popped.Count));
                return new ErrorQueueDrainResult(popped, ReachedEmpty: false);
            }

            // Code 0 (or +0) indicates an empty queue; anything else is a real error to
            // capture. Parse the numeric prefix rather than substring-matching "No error" so a
            // hypothetical error message containing that phrase can't be mistaken for the
            // terminator.
            if (ScpiResponseClassifier.TryParseSystemErrorReplyCode(reply, out var code) && code == 0)
            {
                return new ErrorQueueDrainResult(popped, ReachedEmpty: true);
            }

            popped.Add(reply);
        }

        SafeLog(() => _logger.LogWarning("[DrainErrorQueueAsync] Did not converge after {MaxIterations} iterations; queue may still contain entries.", maximumIterations));
        return new ErrorQueueDrainResult(popped, ReachedEmpty: false);
    }

    /// <summary>
    /// Lowest capability-document schema version daqifi-core will parse.
    /// </summary>
    public const int MinimumCapabilityDocumentApiVersion = 1;

    /// <summary>
    /// Highest capability-document schema version daqifi-core has been written against.
    /// </summary>
    /// <remarks>
    /// The firmware bumps its schema version only on a <i>breaking</i> change — a field
    /// renamed, removed, retyped, given new semantics, or the layout reshaped — while additive
    /// fields ship without a bump. A version above this one is therefore a document whose
    /// existing fields may no longer mean what this parser assumes, and trusting it could hand
    /// a consumer a plausible but wrong number. Such a device keeps its board-derived
    /// capabilities instead, which is the same safe outcome as a device that cannot answer at
    /// all. Raise this constant together with the parser when adopting a newer schema.
    /// </remarks>
    public const int MaximumCapabilityDocumentApiVersion = 2;

    /// <summary>
    /// Gap between the queries sent in one capability exchange, so the firmware's SCPI parser
    /// sees separate commands rather than one write it has to split.
    /// </summary>
    private const int CapabilityQuerySpacingMs = 50;

    /// <summary>Time allowed for the first line of the capability response.</summary>
    private static readonly TimeSpan CapabilityDocumentResponseTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Inactivity window that ends capability-document collection. The document is a single
    /// line of several kilobytes, so the window has to outlast the gaps <i>within</i> the
    /// transfer — otherwise, on a device that echoes commands, the echo would start the
    /// completion clock and cut the response off before its only useful line. Measured on the
    /// bench NQ1 over USB CDC: 8 KB delivered in ~25 ms end to end, longest inter-chunk gap
    /// 8 ms. 250 ms is an order of magnitude of headroom over that while keeping the cost to
    /// the connect sequence small.
    /// </summary>
    /// <remarks>
    /// The window measures gaps between <i>bytes</i>, as the paragraph above assumes, only since
    /// issue #977. Before it, only a complete line restarted the window, so after the
    /// <c>APIVersion?</c> reply it measured the document's whole transfer time instead. Over
    /// WiFi that was more than 250 ms in 5 of 27 bench reads (327 to 664 ms), and the read
    /// returned no document and released the device while the rest of it was still arriving.
    /// </remarks>
    private static readonly TimeSpan CapabilityDocumentCompletionTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Reads the device's capability document (<c>CONFigure:CAPabilities:JSON?</c>) and
    /// overlays it onto <see cref="DeviceMetadata.Capabilities"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Best-effort and non-destructive to what is already known. The read is skipped unless
    /// <see cref="Supports"/> reports <see cref="DeviceFeature.CapabilityDocument"/> (firmware
    /// v3.5.0 and newer), and the document is only trusted after
    /// <c>CONFigure:CAPabilities:APIVersion?</c> reports a schema version this parser
    /// understands. Any other outcome — an unanswered query, an out-of-range schema version,
    /// an unparseable reply — returns <c>null</c> and leaves the board-derived capabilities
    /// exactly as they were.
    /// </para>
    /// <para>
    /// The overlay is a merge: <see cref="DeviceCapabilities.FromDeviceType"/> remains the
    /// bootstrap and the fallback for every field the document does not state
    /// (<see cref="CapabilityDocument.OverlayOnto"/>). <see cref="InitializeAsync"/> calls this
    /// once, after the device reports its board and firmware version. Call it again whenever a
    /// fresh <see cref="CapabilityStreaming.CurrentMaximumSampleRateHz"/> is needed — that figure is
    /// computed from the channel set enabled at the moment of the read, so it goes stale as
    /// soon as the enabled set changes.
    /// </para>
    /// <para>
    /// On firmware v3.9.0 and newer (<see cref="DeviceFeature.StoredSampleRateQuery"/>) the
    /// same exchange also asks <c>SYSTem:STReam:START?</c>, the rate the device has stored, so
    /// that a <see cref="DaqifiStreamingDevice"/> reports the device's rate rather than its own
    /// default until a rate is chosen (#960). It rides here because a separate exchange would
    /// cost the connect sequence hundreds of milliseconds for one integer. Its outcome never
    /// affects the document's: a missing or unusable answer leaves the rate as it was.
    /// </para>
    /// <para>
    /// This runs a text-mode exchange, which stops decoding protobuf frames for its duration.
    /// Do not call it while streaming.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">A cancellation token to observe while reading.</param>
    /// <returns>
    /// The parsed document, which has already been applied to <see cref="Metadata"/>; or
    /// <c>null</c> when the device did not supply one this parser can trust.
    /// </returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    public virtual async Task<CapabilityDocument?> ReadCapabilityDocumentAsync(
        CancellationToken cancellationToken = default)
    {
        EnsureConnected();

        if (!Supports(DeviceFeature.CapabilityDocument))
        {
            SafeLog(() => _logger.LogDebug(
                "[ReadCapabilityDocumentAsync] Skipped: the device does not report support for the capability document."));
            return null;
        }

        var readStoredStreamingRate = Supports(DeviceFeature.StoredSampleRateQuery);

        // Both queries go out in one text exchange. Each exchange costs far more than either
        // reply does — its settle window and completion window alone are hundreds of
        // milliseconds — so a second exchange would roughly double what this adds to the
        // connect sequence, to fetch a document that measures 8 KB in ~25 ms. The version
        // is still checked before the document is *trusted*, which is what the gate is for;
        // asking for both up front only means a device on an unreadable schema transferred a
        // document that is then discarded. The stored-rate query joins them for the same
        // reason, and goes last: StoredStreamingRateReply finds its answer by its position
        // after the document.
        var lines = await ExecuteTextCommandAsync(
            async token =>
            {
                Send(ScpiMessageProducer.GetCapabilitiesApiVersion);
                await Task.Delay(TimeSpan.FromMilliseconds(CapabilityQuerySpacingMs), _timeProvider, token).ConfigureAwait(false);
                Send(ScpiMessageProducer.GetCapabilitiesJson);

                if (readStoredStreamingRate)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(CapabilityQuerySpacingMs), _timeProvider, token).ConfigureAwait(false);
                    Send(ScpiMessageProducer.GetStoredSampleRate);
                }
            },
            responseTimeout: CapabilityDocumentResponseTimeout,
            completionTimeout: CapabilityDocumentCompletionTimeout,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        // The reply describes the board on the connection it was read on.
        ThrowIfInitializationOvertaken();

        // One parse anchors everything else: the version is looked for before this line and the
        // stored rate is the line after it.
        var documentIndex = StoredStreamingRateReply.FindCapabilityDocument(lines, out var parsedDocument);
        var document = TryApplyCapabilityDocument(lines, documentIndex, parsedDocument);

        // After the document, so the rate is checked against the sampling ceiling the document
        // may just have set. Whether a rate has been configured at all is only taken from a
        // document that was trusted; an untrusted one leaves it unknown. The firmware reports
        // actual_rate_millihz as 0 until a start configures a rate (Streaming_IsRateConfigured,
        // v3.9.0), which is what tells the 1 Hz boot placeholder apart from a 1 Hz somebody
        // started at: START? answers 1 for both.
        if (readStoredStreamingRate)
        {
            if (StoredStreamingRateReply.TryParse(lines, documentIndex, out var storedRateHz))
            {
                var rateConfigured = document?.Streaming?.Timing?.ActualRateMillihertz is { } actualRateMillihertz
                    ? actualRateMillihertz != 0
                    : (bool?)null;
                OnStoredStreamingRateRead(storedRateHz, rateConfigured);
            }
            else
            {
                SafeLog(() => _logger.LogDebug(
                    "[ReadCapabilityDocumentAsync] The device did not report a usable stored streaming rate; keeping the current rate."));
            }
        }

        return document;
    }

    /// <summary>
    /// Receives the streaming rate the device reported it has stored
    /// (<c>SYSTem:STReam:START?</c>). The base device keeps no streaming rate, so it ignores it.
    /// </summary>
    /// <param name="rateHz">The reported rate, in Hz; not yet range-checked.</param>
    /// <param name="rateConfigured">
    /// Whether the trusted capability document says a rate has been configured since power-up
    /// (<c>streaming.timing.actual_rate_millihz</c> non-zero), or <c>null</c> when that is unknown.
    /// </param>
    internal virtual void OnStoredStreamingRateRead(int rateHz, bool? rateConfigured)
    {
    }

    /// <summary>
    /// Asks the device for the most it can stream as it is configured right now — interface,
    /// format and enabled channels — without applying anything else the capability document says.
    /// </summary>
    /// <remarks>
    /// The firmware computes <c>current_max_rate_hz</c> for the interface a stream has been routed
    /// to, so after routing it to the SD card this is the ceiling an SD log start is checked
    /// against. The document is deliberately not applied: the routing is temporary, and a cap
    /// that described the SD card would go on governing live starts after the log ends.
    /// </remarks>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <returns>The device's current maximum rate in Hz, or <c>null</c> when the reply held no usable document.</returns>
    internal async Task<int?> ReadCurrentMaximumStreamingRateAsync(CancellationToken cancellationToken)
    {
        var lines = await ExecuteTextCommandAsync(
            _ =>
            {
                Send(ScpiMessageProducer.GetCapabilitiesJson);
                return Task.CompletedTask;
            },
            responseTimeout: CapabilityDocumentResponseTimeout,
            completionTimeout: CapabilityDocumentCompletionTimeout,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return CapabilityDocumentParser.TryParseLines(lines, out var document)
            ? document.Streaming?.CurrentMaximumSampleRateHz
            : null;
    }

    /// <summary>
    /// Vets the capability exchange's lines and, when they hold a document this parser can
    /// trust, applies it.
    /// </summary>
    /// <param name="lines">The lines of the capability exchange.</param>
    /// <param name="documentIndex">The index of the document's line in <paramref name="lines"/>, or <c>-1</c>.</param>
    /// <param name="document">The document parsed from that line, or <c>null</c> when no line parsed.</param>
    /// <returns>The applied document, or <c>null</c> when nothing was applied.</returns>
    private CapabilityDocument? TryApplyCapabilityDocument(
        IReadOnlyList<string> lines,
        int documentIndex,
        CapabilityDocument? document)
    {
        // The version is only looked for before the document, which is where its query puts it.
        // On firmware 3.9.0+ the stored-rate reply follows the document and is a bare integer
        // too, so a version reply that never arrived would otherwise be stood in for by the rate
        // — and a device storing 2 Hz would vouch for a schema-2 document nothing checked.
        var versionLines = documentIndex >= 0 ? lines.Take(documentIndex) : lines;

        if (!CapabilityDocumentParser.TryParseApiVersion(versionLines, out var apiVersion))
        {
            SafeLog(() => _logger.LogDebug(
                "[ReadCapabilityDocumentAsync] The device did not report a capability schema version; keeping board-derived capabilities."));
            return null;
        }

        if (apiVersion < MinimumCapabilityDocumentApiVersion || apiVersion > MaximumCapabilityDocumentApiVersion)
        {
            SafeLog(() => _logger.LogDebug(
                "[ReadCapabilityDocumentAsync] Capability schema version {ApiVersion} is outside the supported range {MinVersion}..{MaxVersion}; keeping board-derived capabilities.",
                apiVersion,
                MinimumCapabilityDocumentApiVersion,
                MaximumCapabilityDocumentApiVersion));
            return null;
        }

        if (document == null)
        {
            SafeLog(() => _logger.LogDebug(
                "[ReadCapabilityDocumentAsync] The capability document did not parse; keeping board-derived capabilities."));
            return null;
        }

        // The document body carries the same schema version the query reports — the firmware
        // emits both from one macro. If they disagree, the two halves of this exchange did not
        // come from one coherent response (a stale or interleaved line), so the version that
        // was vetted above is not the version of the document in hand. Fail closed rather than
        // apply a document nothing actually vouched for.
        if (document.SchemaVersion != apiVersion)
        {
            SafeLog(() => _logger.LogDebug(
                "[ReadCapabilityDocumentAsync] The document reports schema version {DocumentVersion} but the device reported {ApiVersion}; keeping board-derived capabilities.",
                document.SchemaVersion,
                apiVersion));
            return null;
        }

        UpdateMetadata(metadata => metadata.WithCapabilityDocument(document));

        // The document is also the only description of the device's DAC channels, so this is
        // the moment they can be modelled (#499).
        SyncAnalogOutputChannelsFromCapabilities();

        // The document is the only place the device says what its analog readings are measured
        // in, so this is where a channel learns its unit (#501). Never overwrites a scaling a
        // caller configured, which matters because this method is re-run on every capability
        // refresh.
        var unitsApplied = CapabilityChannelUnits.Apply(GetChannelsSnapshot(), document);
        if (unitsApplied > 0)
        {
            SafeLog(() => _logger.LogDebug(
                "[ReadCapabilityDocumentAsync] Applied the document's unit to {ChannelCount} analog channel(s).",
                unitsApplied));
        }

        return document;
    }

    /// <summary>
    /// Raises the <see cref="MessageReceived"/> event when a message is received from the device.
    /// </summary>
    /// <remarks>
    /// Called for every device frame. The event arguments are only created while
    /// <see cref="MessageReceived"/> has a subscriber, because on a streaming device they would
    /// otherwise be an allocation per frame with nowhere to go (issue #490).
    /// </remarks>
    /// <param name="message">The message received from the device.</param>
    protected virtual void OnMessageReceived(DaqifiOutMessage message)
    {
        var handler = MessageReceived;
        if (handler == null)
        {
            return;
        }

        EventRaiser.Raise(
            handler, this, new MessageReceivedEventArgs(message), nameof(MessageReceived), ReportDispatchError);
    }

    /// <summary>
    /// Calls <see cref="OnMessageReceived"/>, containing what an override throws of its own.
    /// </summary>
    /// <remarks>
    /// An override is reported exactly as a subscriber is and, like one, cannot cost the frame the
    /// decoding that follows this call.
    /// </remarks>
    /// <param name="message">The message received from the device.</param>
    private void DispatchMessageReceived(DaqifiOutMessage message)
    {
        try
        {
            OnMessageReceived(message);
        }
        catch (Exception ex)
        {
            ReportDispatchError(this, nameof(OnMessageReceived), ex);
        }
    }

    /// <summary>
    /// Reports a consumer that threw while a message was being dispatched to it, under the source
    /// the message consumer itself reports such a failure with.
    /// </summary>
    private static void ReportDispatchError(DaqifiDevice device, string eventName, Exception error) =>
        device.RaiseDeviceError(DeviceErrorSource.MessageConsumer, error);

    /// <summary>
    /// Handles transport status changes and updates the device state accordingly.
    /// </summary>
    /// <param name="sender">The transport that raised the event.</param>
    /// <param name="e">The transport status event arguments.</param>
    private void OnTransportStatusChanged(object? sender, TransportStatusEventArgs e)
    {
        // Transport connected: device status on the way up is managed by Connect(), so there
        // is nothing to do here.
        if (e.IsConnected)
        {
            return;
        }

        HandleConnectionLost(e.Connection);
    }

    /// <summary>
    /// Makes checking for a live session, snapshotting it and moving it to
    /// <see cref="DeviceState.Lost"/> one step, so a drop seen by both the transport's event and the
    /// check at the end of a connect is handled by one of them. Never held across a subscriber.
    /// </summary>
    private readonly Lock _connectionLostLock = new();

    /// <summary>
    /// Moves the live session to <see cref="DeviceState.Lost"/> and starts a reconnect if the policy
    /// allows one. Does nothing when no session is live, or when the loss is not this session's.
    /// </summary>
    /// <param name="connection">The connection that was lost, or <c>null</c> when the transport did not say.</param>
    private void HandleConnectionLost(object? connection)
    {
        int epochAtDrop;
        StateChangeQueue.Change change;
        lock (_connectionLostLock)
        {
            while (true)
            {
                long version;
                object? current;
                lock (_lifecycleTransitionLock)
                {
                    // Only report Lost for unexpected drops, not during an intentional Disconnect() call
                    if (!DeviceLifecycleTable.IsLive(_state))
                    {
                        return;
                    }

                    version = _lifecycleVersion;
                    current = _connection;
                }

                // A report can be held up on its way here until a reconnect has replaced the
                // connection it is about, and must not take the new one down.
                if (IsAboutAnotherConnection(connection, current))
                {
                    return;
                }

                // Snapshots the session BEFORE anything observes the drop: raising Lost runs consumer
                // handlers synchronously on this thread, and a handler is free to tear the device down
                // from inside it. ReconnectSupervisor.PrepareForDrop carries the full reasoning.
                _reconnect.PrepareForDrop();

                lock (_lifecycleTransitionLock)
                {
                    // The device moved on while this looked at it. Look again: an initialization that
                    // started has still lost its connection, and a teardown or a connect has not.
                    if (_lifecycleVersion != version)
                    {
                        continue;
                    }

                    // The session's own epoch, not the supervisor's current one: that may already be
                    // the epoch of a caller waiting to disconnect or connect, whose call decides what
                    // happens next.
                    epochAtDrop = _settledEpoch;
                    change = CommitChange(DeviceState.Lost);
                    break;
                }
            }
        }

        Announce(change);

        // Behind the announcement, which waits for a connect in progress on this flow to end.
        _lifecycleGate.RunOnceReleased(() => _reconnect.BeginIfEnabled(epochAtDrop));
    }

    /// <summary>Whether a reported loss is about a connection the live session is not on.</summary>
    /// <param name="lost">The connection the report names, or <c>null</c>.</param>
    /// <param name="current">The connection the live session is on, or <c>null</c> when it is not known.</param>
    private bool IsAboutAnotherConnection(object? lost, object? current)
    {
        if (lost != null && current != null)
        {
            return !ReferenceEquals(lost, current);
        }

        // A transport from outside this library cannot say which connection it lost. While it reads
        // open the live one is not it, provided the transport reads closed before it reports.
        return (lost != null || _transportClosesBeforeReporting) && _transport is { IsConnected: true };
    }

    /// <summary>
    /// Records that nobody is waiting on <paramref name="epoch"/> any more: the call that took it
    /// has built its session, or has failed and left whatever session there was.
    /// </summary>
    private void SettleEpoch(int epoch)
    {
        lock (_lifecycleTransitionLock)
        {
            _settledEpoch = Math.Max(_settledEpoch, epoch);
        }
    }

    #region Automatic reconnection (issue #379)

    /// <summary>
    /// The reconnect loop, extracted whole (issue #480). This class keeps the public surface
    /// below — the policy, the three events, <see cref="IsReconnecting"/> and
    /// <see cref="CancelReconnect"/> — and the supervisor owns the mechanism: the single-flight
    /// guard, the session epoch, the backoff ladder, the supersede/unwind protocol and the
    /// give-up report.
    /// </summary>
    private readonly ReconnectSupervisor _reconnect;

    /// <summary>
    /// Gets or sets the policy for re-establishing a session after
    /// <see cref="DeviceState.Lost"/>. Disabled by default: a drop is reported and nothing
    /// else happens, exactly as it always has been.
    /// </summary>
    /// <remarks>
    /// <para>
    /// With <see cref="ReconnectOptions.Enabled"/> set, a detected drop starts a background
    /// loop that reconnects the <em>same</em> endpoint, re-runs <see cref="InitializeAsync"/>,
    /// and restores the session state Core owns — the channel enable set, the streaming
    /// frequency, and an interrupted stream. Progress arrives on <see cref="ReconnectAttempt"/>
    /// / <see cref="Reconnected"/> / <see cref="ReconnectFailed"/> and as
    /// <see cref="DeviceState.Retrying"/> between attempts.
    /// </para>
    /// <para>
    /// Deliberately <b>not</b> restored: anything the device owns rather than Core (DIO
    /// directions and output levels, PWM state, analog outputs, calibration written to RAM), an
    /// SD logging session, and any in-flight operation — an SD download interrupted by a drop
    /// fails, and is not resumed or retried.
    /// </para>
    /// <para>
    /// Same-endpoint only. A serial device that comes back on a different port path, or a
    /// device whose IP address changed, is a new endpoint and needs a fresh
    /// <c>DaqifiDeviceFactory</c> connect. Failing over to a different transport is out of
    /// scope entirely.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when set to null.</exception>
    public ReconnectOptions ReconnectOptions
    {
        get => _reconnect.Options;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _reconnect.Options = value;
        }
    }

    /// <summary>
    /// Occurs before each automatic reconnect attempt, carrying the attempt number and the
    /// backoff wait that precedes it.
    /// </summary>
    /// <remarks>
    /// Raised on a background thread, like every event in this group. Handlers should do the
    /// minimum; one that throws is caught and ignored.
    /// </remarks>
    public event EventHandler<ReconnectAttemptEventArgs>? ReconnectAttempt;

    /// <summary>
    /// Occurs once an automatic reconnect has restored the session — the device is connected,
    /// re-initialized, its channel configuration re-applied, and an interrupted stream running
    /// again.
    /// </summary>
    public event EventHandler<ReconnectedEventArgs>? Reconnected;

    /// <summary>
    /// Occurs when automatic reconnection stops without restoring the session, because it ran
    /// out of attempts or was cancelled.
    /// </summary>
    /// <remarks>
    /// Running out of attempts is also raised on <see cref="ErrorOccurred"/> with
    /// <see cref="DeviceErrorSource.Reconnect"/> and leaves the device on
    /// <see cref="DeviceState.Failed"/>, so giving up is impossible to miss even with
    /// nothing subscribed here. Cancellation is not an error and does neither.
    /// </remarks>
    public event EventHandler<ReconnectFailedEventArgs>? ReconnectFailed;

    /// <summary>
    /// Gets a value indicating whether an automatic reconnect is currently in progress.
    /// </summary>
    public bool IsReconnecting => _reconnect.IsRunning;

    /// <summary>
    /// Stops any automatic reconnect in progress. Safe to call at any time, including when
    /// nothing is reconnecting.
    /// </summary>
    /// <remarks>
    /// The loop unwinds at its next checkpoint — it does not interrupt a connect attempt
    /// already in flight — and reports <see cref="ReconnectFailed"/> with
    /// <see cref="ReconnectFailedEventArgs.WasCanceled"/> set. The device is left on
    /// <see cref="DeviceState.Lost"/>: the connection really is gone, and nothing is
    /// trying to bring it back. This returns immediately rather than waiting for the loop, so
    /// it is safe to call from a device event handler.
    /// </remarks>
    public void CancelReconnect() => _reconnect.Cancel();

    /// <summary>
    /// Raises one of the reconnect events, isolating the loop and the other subscribers from one
    /// that throws — the same guarantee <see cref="RaiseDeviceError"/> and <c>SendFailed</c> give.
    /// </summary>
    /// <remarks>
    /// Stays on the device rather than moving into <see cref="ReconnectSupervisor"/> because the
    /// <c>sender</c> a subscriber sees has to be the device that declares the event, not the
    /// collaborator that decided to raise it.
    /// </remarks>
    private void RaiseReconnectEvent<TArgs>(
        EventHandler<TArgs>? handler,
        TArgs args,
        string eventName)
        where TArgs : EventArgs =>
        EventRaiser.Raise(handler, this, args, eventName, LogSubscriberError);

    /// <summary>
    /// Logs a subscriber that threw, for the events whose failures go no further than the log.
    /// </summary>
    private static void LogSubscriberError(DaqifiDevice device, string eventName, Exception error) =>
        SafeLog(() => device._logger.LogWarning(error, "[{EventName}] subscriber threw", eventName));

    /// <summary>
    /// When overridden in a derived class, records the session state that a reconnect should
    /// restore. Called on the thread that detected the drop, before anything else observes it,
    /// and only when reconnect is enabled.
    /// </summary>
    /// <remarks>
    /// The base device owns nothing session-shaped — its channel collection is repopulated from
    /// the device's own status message on every connect — so this does nothing here.
    /// <see cref="DaqifiStreamingDevice"/> overrides it to record which channels were enabled
    /// and whether a stream was running.
    /// </remarks>
    private protected virtual void CaptureSessionSnapshot()
    {
    }

    /// <summary>
    /// When overridden in a derived class, re-applies the state recorded by
    /// <see cref="CaptureSessionSnapshot"/> to a device that has just been reconnected and
    /// re-initialized.
    /// </summary>
    /// <param name="options">The policy governing this reconnect.</param>
    /// <param name="cancellationToken">Cancelled if reconnection is cancelled.</param>
    /// <returns><c>true</c> if an interrupted stream was restarted.</returns>
    private protected virtual Task<bool> RestoreSessionSnapshotAsync(
        ReconnectOptions options,
        CancellationToken cancellationToken) => Task.FromResult(false);

    #endregion

    #region IReconnectHost — the supervisor's view of this device

    /// <inheritdoc />
    ILogger IReconnectHost.Logger => _logger;

    /// <inheritdoc />
    string IReconnectHost.Name => Name;

    /// <inheritdoc />
    TimeProvider IReconnectHost.TimeProvider => _timeProvider;

    /// <inheritdoc />
    DeviceState IReconnectHost.State => State;

    /// <inheritdoc />
    bool IReconnectHost.IsDisposed => _state == DeviceState.Disposed;

    /// <inheritdoc />
    bool IReconnectHost.IsDisconnecting => _state == DeviceState.Disconnecting;

    /// <inheritdoc />
    bool IReconnectHost.HasTransport => _transport != null;

    /// <inheritdoc />
    bool IReconnectHost.CallerWantsDisconnected => _callerWantsDisconnected;

    /// <inheritdoc />
    DeviceIdentity IReconnectHost.CurrentIdentity => DeviceIdentity.ForReconnectCheck(Metadata);

    /// <inheritdoc />
    bool IReconnectHost.InitializationVerifiesIdentity(DeviceIdentity identityAtDrop) =>
        ExpectedSerialNumber is { } serial
        && identityAtDrop.SerialNumber == serial.ToString(CultureInfo.InvariantCulture);

    /// <inheritdoc />
    Task<DeviceIdentity> IReconnectHost.ReadIdentityAsync(CancellationToken cancellationToken) =>
        ReadIdentityAsync(DefaultChannelPopulationTimeout, cancellationToken);

    private async Task<DeviceIdentity> ReadIdentityAsync(
        TimeSpan timeout, CancellationToken cancellationToken, long? initializationTicket = null)
    {
        // Issues #1110 and #1196. The board has to identify itself before setup because
        // initialization stops a running stream, sets the power state and the stream format, and
        // rewrites the metadata and channels — none of which belongs on a board that turns out to
        // be a different one. SYSInfoPB? and *IDN? only read, in any power state.
        //
        // The handler sees status frames only and touches nothing but this wait.
        // InitializeAsync builds its own handler. Cleared only if still ours, so a handler
        // installed by anything that overtook this probe is never taken away.
        var reported = new TaskCompletionSource<DeviceIdentity>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new ProtobufProtocolHandler(
            statusMessageHandler: message => reported.TrySetResult(DeviceIdentity.FromStatus(message)));

        lock (_lifecycleTransitionLock)
        {
            if (initializationTicket is { } ticket && ticket != _lifecycleVersion)
            {
                throw new DeviceNotConnectedException(ConnectionChangedDuringInitialization);
            }

            _protocolHandler = probe;
        }

        void ThrowIfOvertaken()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (initializationTicket is { } ticket && !OwnsInitialization(ticket))
            {
                throw new DeviceNotConnectedException(ConnectionChangedDuringInitialization);
            }
        }

        try
        {
            var clock = _timeProvider;
            var startedAt = clock.GetTimestamp();

            while (true)
            {
                ThrowIfOvertaken();

                var remaining = timeout - clock.GetElapsedTime(startedAt);
                if (remaining <= TimeSpan.Zero)
                {
                    break;
                }

                // Re-sent each round: a serial port that has just come back can miss the first.
                Send(ScpiMessageProducer.GetDeviceInfo);

                var pause = remaining < ChannelPopulationPollInterval ? remaining : ChannelPopulationPollInterval;
                await Task.WhenAny(reported.Task, Task.Delay(pause, clock, cancellationToken)).ConfigureAwait(false);
                if (reported.Task.IsCompleted)
                {
                    return await reported.Task.ConfigureAwait(false);
                }

                ThrowIfOvertaken();

                // Firmware 3.10.0 refuses SYSInfoPB? while the board streams or records, and on the
                // connection that carries the stream it does so in silence. It answers *IDN? in
                // every state (issue #1233). Asked only now, so an idle board, which has answered
                // by here, is sent nothing more than before, and only with time left for the reply.
                remaining = timeout - clock.GetElapsedTime(startedAt);
                if (remaining >= IdentificationResponseTimeout
                    && await ReadIdentificationAsync(remaining, cancellationToken).ConfigureAwait(false) is { } identity)
                {
                    return identity;
                }
            }

            if (reported.Task.IsCompleted)
            {
                return await reported.Task.ConfigureAwait(false);
            }

            throw new TimeoutException(
                $"Device '{Name}' did not say which board it is within {timeout.TotalSeconds:0.###} s, "
                + "so it could not be identified.");
        }
        finally
        {
            Interlocked.CompareExchange(ref _protocolHandler, null, probe);
        }
    }

    /// <summary>
    /// The longest <see cref="ReadIdentificationAsync"/> waits for a first line. The reply takes
    /// milliseconds. A board that streams on this connection keeps lines coming, and one exchange
    /// then ends after five times this, or when the identity check runs out of time.
    /// </summary>
    private static readonly TimeSpan IdentificationResponseTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Asks the board <c>*IDN?</c> once. The identity has a serial number and no MAC address.
    /// </summary>
    /// <param name="remaining">
    /// What is left of the time for the identity check. A reply after it does not count: the caller
    /// takes control of the board on a match, and must not do that once the check has timed out.
    /// </param>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <returns>The identity, or <c>null</c> when no readable reply came in time.</returns>
    private async Task<DeviceIdentity?> ReadIdentificationAsync(TimeSpan remaining, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> lines;
        using var deadline = new CancellationTokenSource(remaining, _timeProvider);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

        // Ends on the reply. Without this, a board that streams on this connection would hold the
        // exchange open to its limit, because its frames read as lines that never stop.
        using (EnableTerminatorShortCircuit())
        {
            try
            {
                lines = await ExecuteTextCommandAsync(
                    () => Send(ScpiMessageProducer.GetDeviceIdentity),
                    responseTimeout: IdentificationResponseTimeout,
                    cancellationToken: either.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (deadline.IsCancellationRequested)
        {
            return null;
        }

        return lines.Select(IdentificationReply.TryRead).FirstOrDefault(reply => reply != null) is { } identity
            ? DeviceIdentity.FromStatus(identity)
            : null;
    }

    /// <inheritdoc />
    bool? IReconnectHost.IsEndpointPresent() =>
        _transport is SerialStreamTransport serial ? serial.TryObserveReturningPort() : null;

    /// <inheritdoc />
    void IReconnectHost.ConnectCore(int sessionEpoch) => ConnectCore(sessionEpoch);

    /// <inheritdoc />
    void IReconnectHost.DisconnectCore(DeviceState finalState) => DisconnectCore(finalState);

    /// <inheritdoc />
    Task IReconnectHost.InitializeAsync(CancellationToken cancellationToken) =>
        InitializeAsync(cancellationToken: cancellationToken);

    /// <inheritdoc />
    void IReconnectHost.CaptureSessionSnapshot() => CaptureSessionSnapshot();

    /// <inheritdoc />
    Task<bool> IReconnectHost.RestoreSessionSnapshotAsync(
        ReconnectOptions options,
        CancellationToken cancellationToken) => RestoreSessionSnapshotAsync(options, cancellationToken);

    /// <inheritdoc />
    void IReconnectHost.RaiseReconnectAttempt(ReconnectAttemptEventArgs args) =>
        RaiseReconnectEvent(ReconnectAttempt, args, nameof(ReconnectAttempt));

    /// <inheritdoc />
    void IReconnectHost.RaiseReconnected(ReconnectedEventArgs args) =>
        RaiseReconnectEvent(Reconnected, args, nameof(Reconnected));

    /// <inheritdoc />
    void IReconnectHost.RaiseReconnectFailed(ReconnectFailedEventArgs args) =>
        RaiseReconnectEvent(ReconnectFailed, args, nameof(ReconnectFailed));

    /// <inheritdoc />
    void IReconnectHost.RaiseDeviceError(DeviceErrorSource source, Exception error) =>
        RaiseDeviceError(source, error);

    #endregion

    /// <summary>
    /// Logs a message that the producer's background thread could not deliver.
    /// </summary>
    /// <remarks>
    /// <see cref="IMessageProducer{T}.Send"/> is fire-and-forget, so this is the device's only
    /// visibility into a command that never reached the wire (issue #408). Purely observational:
    /// it does not change <see cref="State"/> or retry the message — the producer already keeps
    /// draining the rest of the queue on its own.
    /// </remarks>
    private void OnMessageSendFailed(object? sender, MessageSendFailedEventArgs<string> e)
    {
        SafeLog(() => _logger.LogWarning(
            e.Error,
            "A queued message was not delivered to the device (timeout: {IsTimeout}).",
            e.IsTimeout));

        // A throwing subscriber must not be allowed to take down the producer's
        // background thread, nor keep the failure from the other subscribers.
        EventRaiser.Raise(SendFailed, this, e, nameof(SendFailed), onSubscriberThrew: null);
    }

    /// <summary>
    /// Forwards a message-consumer failure (a failed read, a parse error, or a subscriber that
    /// threw) to <see cref="ErrorOccurred"/>.
    /// </summary>
    /// <remarks>
    /// Nothing in Core subscribed to <see cref="IMessageConsumer{T}.ErrorOccurred"/> before
    /// issue #378, so these failures were raised into an empty event and lost. Forwarding them
    /// is purely additive — the consumer's own back-off and the transport's drop escalation are
    /// unchanged by whether anyone is listening here.
    /// </remarks>
    private void OnConsumerErrorOccurred(object? sender, MessageConsumerErrorEventArgs e)
    {
        RaiseDeviceError(DeviceErrorSource.MessageConsumer, e.Error, e.RawData);
    }

    /// <summary>
    /// Logs a background failure and raises <see cref="ErrorOccurred"/> for it, subject to the
    /// throttle policy documented on that event.
    /// </summary>
    /// <param name="source">The pipeline stage that failed.</param>
    /// <param name="error">The exception that was caught.</param>
    /// <param name="rawData">The bytes being processed at the time, if the stage had any.</param>
    /// <remarks>
    /// Never throws. It runs on background threads inside catch blocks whose entire purpose is
    /// to keep reading and decoding alive, so neither a throwing logger nor a throwing
    /// subscriber may escape — the same isolation <c>SendFailed</c> and the classified-event
    /// raisers use.
    /// </remarks>
    protected void RaiseDeviceError(DeviceErrorSource source, Exception error, byte[]? rawData = null)
    {
        if (error == null)
        {
            return;
        }

        if (!_errorThrottle.ShouldRaise(source, error, out var suppressedCount))
        {
            return;
        }

        SafeLog(() => _logger.LogWarning(
            error,
            "[{Source}] Device '{DeviceName}' background failure ({SuppressedCount} like failure(s) suppressed since the last report).",
            source,
            Name,
            suppressedCount));

        var handler = ErrorOccurred;
        if (handler == null)
        {
            return;
        }

        // A subscriber that throws must not take down the reader loop or the decode path this was
        // raised from. Ignored rather than reported: the report would come straight back here.
        EventRaiser.Raise(
            handler,
            this,
            new DeviceErrorEventArgs(source, error, suppressedCount, rawData),
            nameof(ErrorOccurred),
            onSubscriberThrew: null);
    }

    /// <summary>
    /// Disposes the device and releases resources.
    /// </summary>
    /// <remarks>
    /// Disconnects first, which blocks the calling thread. <see cref="DisposeAsync"/> is the
    /// non-blocking equivalent — prefer <c>await using</c> over <c>using</c> on a UI thread.
    /// </remarks>
    public void Dispose()
    {
        if (!TryClaimDisposal())
        {
            return;
        }

        try
        {
            Disconnect();
        }
        finally
        {
            ReleaseResources();
        }
    }

    /// <summary>
    /// Disposes the device and releases resources without blocking the calling thread, so
    /// <c>await using var device = ...</c> is safe on a UI thread.
    /// </summary>
    /// <remarks>
    /// Equivalent to <see cref="Dispose"/> except that the disconnect it performs first runs
    /// through <see cref="DisconnectAsync"/>. Safe to call more than once, and safe to mix with
    /// <see cref="Dispose"/> — whichever runs first wins and the other becomes a no-op.
    /// </remarks>
    /// <returns>A task representing the asynchronous dispose operation.</returns>
    public async ValueTask DisposeAsync()
    {
        if (!TryClaimDisposal())
        {
            return;
        }

        try
        {
            await DisconnectAsync().ConfigureAwait(false);
        }
        finally
        {
            ReleaseResources();
        }
    }

    /// <summary>
    /// Claims the right to tear this device down, atomically and exactly once.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The gate is taken at the <i>start</i> of disposal rather than published at the end,
    /// because <see cref="DisposeAsync"/> spends real time awaiting
    /// <see cref="DisconnectAsync"/>. A plain "have we finished disposing?" flag leaves that
    /// entire window open, so a concurrent <see cref="Dispose"/> — an <c>await using</c> scope
    /// unwinding while another shutdown path fires, say — would sail through the check and run
    /// a second teardown, disposing the transport and the text-exchange semaphore twice.
    /// </para>
    /// <para>
    /// The loser returns immediately rather than waiting for the winner to finish. That is the
    /// normal contract for a redundant <see cref="IDisposable.Dispose"/> call, and the
    /// alternative — having <see cref="Dispose"/> block on the in-flight
    /// <see cref="DisposeAsync"/> — would reintroduce on the calling thread exactly the stall
    /// this class now exists to avoid.
    /// </para>
    /// </remarks>
    /// <returns><c>true</c> for the first caller only.</returns>
    private bool TryClaimDisposal() => Interlocked.Exchange(ref _disposeClaimed, 1) == 0;

    /// <summary>
    /// Releases everything the device owns once it is already disconnected. Shared tail of
    /// <see cref="Dispose"/> and <see cref="DisposeAsync"/>.
    /// </summary>
    /// <remarks>
    /// The transport is already closed by the preceding disconnect, so
    /// <see cref="IDisposable.Dispose"/> on it does not block here. Runs from a
    /// <c>finally</c> so that a disconnect which throws — a serial close can — still releases
    /// the handles rather than leaking them on a device that can never be disposed again.
    /// </remarks>
    private void ReleaseResources()
    {
        try
        {
            ReleaseDerivedResources();
        }
        catch (Exception ex)
        {
            // Disposal must not fail on account of the library's own cleanup — the handles
            // released below are what a caller is actually relying on this for, and a throwing
            // Dispose would hide them behind an exception nobody can act on. Reported rather
            // than swallowed.
            RaiseDeviceError(DeviceErrorSource.Unknown, ex);
        }
        finally
        {
            // Normal disconnect already disposed these in StopMessagePumps and nulled
            // the fields. They are still set when teardown was abandoned
            // (MarkDisconnectedWithoutTeardown never stops the pumps), so dispose here.
            _messageConsumer?.Dispose();
            _messageProducer?.Dispose();
            _transport?.Dispose();
            _operations.Dispose();

            // _statusRefreshGate is deliberately NOT disposed here, which is the one place in
            // this method that breaks the "dispose what you own" habit — so it is worth saying
            // why. SemaphoreSlim only owns an OS handle once somebody reads AvailableWaitHandle,
            // and nothing in this library ever does, so disposing it reclaims nothing; it only
            // poisons the instance. What it would cost is real: Dispose() drops the queue of
            // already-waiting async waiters on the floor without faulting them, so a second
            // refresh sitting behind a first would stop being woken when the first released,
            // and would sit there until the caller's own deadline expired and report a timeout.
            // Leaving the gate alone, that caller is handed the gate immediately, reaches Send,
            // and gets the DeviceNotConnectedException its connectivity guard raises on a
            // disposed device — the fast, accurate answer. _operations makes the opposite trade
            // because OperationSerializer is built for it: every one of its touchpoints already
            // catches ObjectDisposedException. This gate has no such contract, and the object
            // is collected with the device anyway.
            TryTransition(DeviceState.Disposed);
        }
    }

    /// <summary>
    /// Releases what a derived device inside this library owns, ahead of the handles this class
    /// owns.
    /// </summary>
    /// <remarks>
    /// The companion to <see cref="OnStateChanged"/>, and internal for the same
    /// reason. It covers the one teardown a state change cannot: disposing a device that
    /// was never connected, or was already disconnected, has no disconnect to make, so nothing would tell
    /// a live-sample enumeration parked on it that the device is gone (issue #496). An override
    /// that throws is caught and reported on <see cref="ErrorOccurred"/>: the handles this method
    /// exists to release are freed regardless, and <see cref="Dispose()"/> does not fail.
    /// </remarks>
    internal virtual void ReleaseDerivedResources()
    {
    }

    /// <summary>
    /// Initializes the device by running the standard initialization sequence.
    /// </summary>
    /// <param name="channelPopulationTimeout">
    /// Maximum time to wait for the device to report its channel configuration (via the
    /// <see cref="ChannelsPopulated"/> event) before failing. If <c>null</c>, a default of
    /// 8 seconds is used.
    /// </param>
    /// <param name="cancellationToken">A cancellation token to observe while initializing.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    /// <remarks>
    /// The initialization sequence includes:
    /// 1. Disable device echo
    /// 2. Stop any running streaming
    /// 3. Turn device on (if needed)
    /// 4. Set protobuf message format
    /// 5. Query device info and block until the device reports its channel configuration
    ///
    /// <b>Steps 2-4 write global device state.</b> Streaming is a single global state on a DAQiFi
    /// device, so step 2 stops a stream <em>any</em> session started, not just this one:
    /// connecting to a device another session is already streaming silently ends that session's
    /// acquisition. That is the right default when this session owns the device (it also clears a
    /// stream orphaned by a crashed session). Set <see cref="PreserveActiveStream"/> before
    /// calling this to skip steps 2-4 and connect as a non-disruptive observer instead.
    ///
    /// Rather than returning after a fixed delay, the method awaits the first status message
    /// that both reports channels and identifies the device — a part number and a firmware
    /// version — so callers receive a device that is right about itself. A status that reports
    /// channels and no identity is discarded and the request is re-sent; if the wait expires on
    /// nothing better, the connect fails. See <see cref="WaitForChannelsPopulatedAsync"/>.
    /// Serial/CDC devices can take noticeably longer than the previous fixed wait to send
    /// their first status message, so <c>GetDeviceInfo</c> is re-sent periodically until
    /// channels populate or <paramref name="channelPopulationTimeout"/> elapses (which
    /// surfaces a <see cref="TimeoutException"/>).
    ///
    /// <b>One initialization runs per connection.</b> A call made while another is already
    /// initializing the same connection sends nothing: it waits for that call and completes with
    /// its result, success or failure, and that call's <paramref name="channelPopulationTimeout"/>
    /// and <see cref="PreserveActiveStream"/> decision are the ones in effect. Its own
    /// <paramref name="cancellationToken"/> ends only its own wait. If the call it is waiting on
    /// is cancelled, it runs the sequence itself instead of reporting a cancellation its caller
    /// never asked for.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="channelPopulationTimeout"/> is not positive.</exception>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="ScpiInitializationErrorException">Thrown when the device returns a SCPI error during initialization that persists after an internal retry.</exception>
    /// <exception cref="TimeoutException">Thrown when the device does not report a usable channel configuration within <paramref name="channelPopulationTimeout"/> — either because no status message arrived, or because every one that did could not identify the device.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    public virtual async Task InitializeAsync(
        TimeSpan? channelPopulationTimeout = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            throw new DeviceNotConnectedException("Device must be connected before initialization.");
        }

        if (_state == DeviceState.Ready)
        {
            return; // Already initialized
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Validate the effective timeout up front (outside the try) so an invalid
        // configuration surfaces as ArgumentOutOfRangeException rather than a misleading
        // TimeoutException that blames the device, and without flipping device state.
        var effectiveChannelPopulationTimeout = channelPopulationTimeout ?? DefaultChannelPopulationTimeout;
        if (effectiveChannelPopulationTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(channelPopulationTimeout),
                effectiveChannelPopulationTimeout,
                "Channel population timeout must be positive.");
        }

        // One initialization runs per connection (issue #943). A call that finds one already
        // running waits for it and takes its result, so the setup commands go out once. The
        // exception is a first call that was cancelled: that was its caller's choice, not an
        // answer about the device, so this call takes its own turn.
        long ticket;
        TaskCompletionSource? completion;
        StateChangeQueue.Change? change;
        while (!TryBeginInitialization(out ticket, out completion, out var inFlight, out var observed, out change))
        {
            if (inFlight == null)
            {
                // Decided on what the refusal saw, under its lock. Only a teardown somebody
                // asked for may say so: a call that waited on another and then found the link
                // dropped has lost its connection, and telling it the device is shutting down
                // would have its caller suppress the retry it should offer.
                switch (observed)
                {
                    case DeviceState.Ready:
                        return;
                    case DeviceState.Disconnecting:
                        throw new DeviceNotConnectedException(
                            "The device cannot be initialized while its connection is being torn down.",
                            isShuttingDown: true);
                    default:
                        throw new DeviceNotConnectedException("Device must be connected before initialization.");
                }
            }

            try
            {
                await inFlight.WaitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The other call was cancelled. Go round again and start our own.
            }
        }

        // The producer is read before the check below that the ticket still holds, which makes it
        // the one of this initialization's connection.
        var flow = new InitializationFlow(ticket, _messageProducer);

        try
        {
            // Raised here rather than where the state was written: a handler may disconnect from
            // inside it, and then there is nothing left to initialize.
            Announce(change);
            if (!OwnsInitialization(ticket))
            {
                throw new DeviceNotConnectedException(ConnectionChangedDuringInitialization);
            }

            _initializationFlow.Value = flow;

            // Snapshot into a local, once. The setup block and the derived-class hook further
            // down are then handed the same decision explicitly, so it cannot be
            // changed out from under an initialization already in flight — neither by a caller
            // mutating the property nor by a second concurrent InitializeAsync on this same
            // instance. The decision belongs to this operation, so it lives on the stack rather
            // than in a field.
            var preserveActiveStream = PreserveActiveStream;

            // A discovered address may have changed hands since the last reply (#1196).
            // Even stopping an orphaned stream must wait for this check on this connection.
            if (ExpectedSerialNumber is { } serial)
            {
                var reported = await ReadIdentityAsync(
                    effectiveChannelPopulationTimeout, cancellationToken, ticket).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!OwnsInitialization(ticket))
                {
                    throw new DeviceNotConnectedException(ConnectionChangedDuringInitialization);
                }

                // Both values are firmware uint64s in decimal. Never reinterpret an all-digit
                // serial as hexadecimal, or fall back to matching a different discriminator.
                var expected = serial.ToString(CultureInfo.InvariantCulture);
                if (reported.SerialNumber != expected)
                {
                    throw new DeviceIdentityMismatchException(Name, expected, reported);
                }
            }

            // Stop a stream the board may still be running from an earlier session, and wait for
            // its frames to end, before anything below reads a reply (issue #1096). Without a
            // handler, so those frames are dropped rather than taken for this session's data.
            // An observing session leaves the stream alone (#385).
            if (!preserveActiveStream)
            {
                WriteWhileInitializing(() => _protocolHandler = null);
                await WaitForStreamToStopAsync(cancellationToken).ConfigureAwait(false);
            }

            // Set up protocol handler for status messages
            var protocolHandler = new ProtobufProtocolHandler(
                statusMessageHandler: CreateStatusMessageHandler(),
                streamMessageHandler: OnStreamMessageReceived
            );
            WriteWhileInitializing(() => _protocolHandler = protocolHandler);

            // The reader has routed inbound messages here since CompleteConnect, so creating
            // the handler is all it takes for frames to reach it from this point on.

            // Empty the device's error queue before the setup block runs.
            //
            // The device keeps SCPI errors in a queue that survives a disconnect, and the
            // block below ends with one SYSTem:ERRor? whose answer it treats as the verdict on
            // the commands it just sent. One query pops one entry, so a device carrying old
            // entries answered that query with somebody else's error and failed the connect —
            // two stale entries were enough, and a dead stream (#899) leaves one behind on its
            // own (#898). Popping them all first is what makes the verdict mean what it says.
            //
            // An observing session skips the drain for the same reason it skips the terminator:
            // the entries belong to the session actually driving the device.
            if (!preserveActiveStream)
            {
                await OnInitializationStreamStoppedAsync(cancellationToken).ConfigureAwait(false);
                await DrainErrorQueueAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            // Send the text-mode SCPI setup commands via ExecuteTextCommandAsync so that
            // any -200 execution error response is captured rather than silently discarded
            // by the protobuf framing. The reader frames text for the duration of this call
            // and protobuf again afterward, ready to receive the SYSInfoPB? response.
            IReadOnlyList<string> initLines;

            // The short circuit is scoped to this one exchange, not to InitializeAsync as a
            // whole: the capability-document read and everything after it stay on their
            // completion windows. EnableTerminatorShortCircuit explains why this is the one
            // exchange that may finish early on its terminator (issue #667 item 4).
            using (EnableTerminatorShortCircuit())
            {
                // The async setup overload, so the settle delays between commands are awaited
                // rather than blocking the thread-pool thread in Thread.Sleep for 300ms
                // (issue #667, #485 success criterion 3). Awaiting also makes them
                // cancellable, so a cancelled InitializeAsync no longer has to wait out a
                // sleep already in progress before it can observe the token.
                initLines = await ExecuteTextCommandAsync(async token =>
                {
                    // The token is observed immediately before every write, not just by the
                    // delays. An awaited Task.Delay only sees cancellation while it is still
                    // pending, so cancellation landing in the window between a delay
                    // completing and the next Send would otherwise still put a state-changing
                    // command on the wire after the caller had asked to stop.
                    token.ThrowIfCancellationRequested();

                    // Echo is a per-device text-mode setting, not stream state: this session
                    // needs it off to parse its own replies, and the value is the same one any
                    // other Core session already set. Safe to send either way.
                    Send(ScpiMessageProducer.DisableDeviceEcho);

                    // Everything below writes global stream state. A secondary "observe"
                    // session must not touch it — the power-state and stream-format commands
                    // reconfigure the same single acquisition another session is running, and
                    // the derived hook re-routes where that acquisition is sent. (StopStreamData,
                    // which would end it outright (#385), went out before the error-queue drain,
                    // and only for a session that takes control: see WaitForStreamToStopAsync.)
                    //
                    // The terminator below is skipped with them, deliberately. Reading the
                    // error queue pops the entry it returns, so an observe session that asked
                    // for it could consume an error belonging to the session actually driving
                    // the device. That path keeps the old behaviour and still waits out the
                    // full response timeout; it is the rarer one, and not paying 600ms there
                    // is not worth taking an entry that is not ours.
                    if (preserveActiveStream)
                    {
                        return;
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(InitScpiSettleDelayMs), _timeProvider, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();

                    Send(ScpiMessageProducer.TurnDeviceOn);
                    await Task.Delay(TimeSpan.FromMilliseconds(InitScpiSettleDelayMs), _timeProvider, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();

                    Send(ScpiMessageProducer.SetProtobufStreamFormat);
                    await Task.Delay(TimeSpan.FromMilliseconds(InitScpiSettleDelayMs), _timeProvider, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();

                    // Whatever else a derived class needs set before the device is asked to
                    // describe itself. The streaming device routes the stream to USB here, and
                    // that has to happen before the status request rather than after it: the
                    // firmware keeps the stream interface a previous WiFi session left behind,
                    // so a USB connect that asks for status first never receives the reply
                    // (#897).
                    OnSendingInitializationCommands();

                    // None of the commands above answers unless something goes wrong, so
                    // the exchange had nothing to complete on and sat out its whole 1000ms
                    // response timeout on every connect (issue #667 item 2). Asking the error
                    // queue gives it a reply to finish on: the wait loop flips to its 250ms
                    // completion window as soon as this lands, which is the same terminator
                    // trick the SD directory listing already uses for the same reason (#396).
                    //
                    // The settle delay before it is not optional. It is what makes the reply
                    // mean something: the firmware has to have acted on the last command sent
                    // and queued any complaint about it before we ask, or a command that failed
                    // would be reported as "0, No error" and the check below would never see it.
                    await Task.Delay(TimeSpan.FromMilliseconds(InitScpiSettleDelayMs), _timeProvider, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();

                    Send(ScpiMessageProducer.GetSystemError);
                },
                responseTimeout: TimeSpan.FromSeconds(1),
                completionTimeout: InitScpiCompletionTimeout,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            ThrowIfInitializationOvertaken();

            // The device's verdict on the setup commands comes from its error queue: the reply
            // to the SYSTem:ERRor? terminator above, read by its shape wherever it sits. The
            // **ERROR line the firmware volunteers today is only a fallback for when no reply
            // arrived, because the firmware is dropping it (#991, #1146,
            // daqifi-nyquist-firmware#1274). ErrorQueueVerdict is the same reading every other
            // confirming operation uses.
            //
            // The queue was emptied before the block started, so the reply can only be about
            // the commands the block itself sent. Surface a refusal so callers know the device
            // is not in the expected state, via a typed exception so it can be classified
            // without matching on the message. No verdict at all is not treated as a refusal:
            // a slow device produces that, as before.
            //
            // The observe path sent no terminator and did not drain, so any queue-shaped reply
            // in its lines is not about its own commands and must not overrule a refusal it
            // volunteered: there, the volunteered line alone decides, as it always has.
            var refusalLine = preserveActiveStream
                ? initLines.FirstOrDefault(ScpiResponseClassifier.IsScpiErrorLine)
                : ErrorQueueVerdict.Read(initLines).ErrorLine;
            if (refusalLine != null)
            {
                var trimmedErrorLine = refusalLine.Trim();
                var message = $"Device returned a SCPI error during initialization: {trimmedErrorLine}";

                // Firmware 3.10.0 refuses SYSTem:ECHO and SYSInfoPB? alike while a session is live
                // (issue #1233). Nothing it does answer then says which channels the board has, so
                // there is no point in going on: the wait for the channels would only time out.
                if (preserveActiveStream && trimmedErrorLine.Contains("-221", StringComparison.Ordinal))
                {
                    message += ". The device is streaming or recording, and its firmware does not describe the "
                        + "device to another connection until that ends, so it cannot be observed.";
                }

                throw new ScpiInitializationErrorException(
                    message,
                    initLines,
                    trimmedErrorLine);
            }

            // Query device info and block until the device reports its channel
            // configuration. This replaces the previous fixed delay, which returned an
            // unpopulated device on serial/CDC connections whose first status message
            // had not yet arrived.
            await WaitForChannelsPopulatedAsync(
                effectiveChannelPopulationTimeout,
                cancellationToken).ConfigureAwait(false);

            // The next connection's status ends that wait too.
            ThrowIfInitializationOvertaken();

            // Ask the device to describe itself, now that it has reported its board and
            // firmware version — Supports(CapabilityDocument) fails closed on an unknown
            // firmware version, so an earlier read would skip on every device. This is its own
            // SCPI round-trip rather than something folded into status processing: the
            // document does not ride along in the protobuf status message, and a text exchange
            // stops decoding protobuf frames, which is only safe at a quiescent point like this
            // one. It runs before OnDeviceInitializingAsync so derived-class initialization
            // already sees the device's own capabilities.
            await TryReadCapabilityDocumentAsync(cancellationToken).ConfigureAwait(false);
            ThrowIfInitializationOvertaken();

            // Run any derived-class initialization (e.g. routing the stream to USB) as part of
            // this try/catch so a failure there leaves the device in a consistent terminal state
            // rather than a falsely-ready device. Ready is only reached after it succeeds,
            // so a failed init can be safely retried.
            await OnDeviceInitializingAsync(preserveActiveStream, cancellationToken).ConfigureAwait(false);

            // A cancelled initialization must never report Ready. Nothing above is guaranteed
            // to observe the token: the capability read returns early on firmware that does not
            // advertise the document, channel population can short-circuit when the status
            // arrives synchronously, and a derived hook may legitimately have no awaitable work
            // (the observing path and the non-USB path both return immediately). So the
            // invariant is enforced here, at the one transition that matters, rather than relying
            // on every path and every override to check for itself.
            cancellationToken.ThrowIfCancellationRequested();

            flow.Ended = true;

            // Refused when the session this initialized is gone: disconnected, lost or replaced
            // while the sequence ran. Reporting success would hand back a device that is not ready.
            if (!TryCommitTransition(DeviceState.Ready, out change, ticket))
            {
                throw new DeviceNotConnectedException(ConnectionChangedDuringInitialization);
            }

            // Before the announcement, here and below: a handler may block on a second caller that
            // is waiting for this result.
            completion.TrySetResult();
            Announce(change);
        }
        catch (OperationCanceledException canceled)
        {
            // Caller-initiated cancellation is not a device fault. Revert to a
            // non-error state so upstream logic that treats InitializationFailed as a hardware or
            // connection failure isn't misled into reporting a phantom failure. Refused, and
            // rightly, when the session has already gone.
            flow.Ended = true;
            TryCommitTransition(DeviceState.Connected, out change, ticket);
            completion.TrySetCanceled(canceled.CancellationToken);
            Announce(change);
            throw;
        }
        catch (Exception failure)
        {
            // Refused, and rightly, when the session has already gone: a drop or a disconnect is
            // then the truth about the device, not this failure.
            flow.Ended = true;
            TryCommitTransition(DeviceState.InitializationFailed, out change, ticket);
            completion.TrySetException(failure);

            // Reading it marks it observed: with no second caller waiting, nobody else will.
            _ = completion.Task.Exception;
            Announce(change);
            throw;
        }
    }

    private const string ConnectionChangedDuringInitialization =
        "The connection changed while the device was initializing, so it is not ready.";

    /// <summary>
    /// When overridden in a derived class, performs additional device-specific initialization
    /// after the device reports its channel configuration but before it is marked initialized
    /// and ready.
    /// </summary>
    /// <remarks>
    /// This runs inside <see cref="InitializeAsync"/>'s exception handling, so a failure here
    /// leaves the device in a consistent terminal state — cancellation reverts to the connection
    /// state and other faults set <see cref="DeviceState.InitializationFailed"/> — rather than a falsely-ready
    /// device, and the failed initialization can be retried. The base implementation does nothing.
    /// </remarks>
    /// <param name="preserveActiveStream">
    /// The <see cref="PreserveActiveStream"/> decision for <em>this</em> initialization, passed
    /// explicitly rather than read from the device so it cannot change while initialization is in
    /// flight. When <c>true</c>, an override must not send any command that writes global stream
    /// state — stopping, reconfiguring, or re-routing the stream would disturb a session that is
    /// already using the device.
    /// </param>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    protected virtual Task OnDeviceInitializingAsync(
        bool preserveActiveStream,
        CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Sends any further SCPI commands that belong with the ones <see cref="InitializeAsync"/>
    /// uses to put the device into a known state. The base implementation sends nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is called from inside the setup block's own text exchange, after echo off, stop
    /// streaming, power on and the protobuf stream format, and before the
    /// <c>SYSTem:ERRor?</c> terminator. An override's commands therefore reach the device
    /// before it is asked to describe itself, are covered by the same error check as the rest
    /// of the block, and cost no extra round trip.
    /// </para>
    /// <para>
    /// It is not called at all when <see cref="PreserveActiveStream"/> was set for this
    /// initialization. Everything in this part of the block writes global stream state, which a
    /// session already using the device must keep (#385), so an override does not have to check
    /// for itself.
    /// </para>
    /// <para>
    /// The exchange is already in text mode, with the reader framing reply lines, so an override
    /// may only <see cref="Send{T}"/>. It must not start another text exchange and must not
    /// block.
    /// </para>
    /// </remarks>
    private protected virtual void OnSendingInitializationCommands()
    {
    }

    /// <summary>
    /// Does what has to follow the stop <see cref="InitializeAsync"/> begins with, once the frames of
    /// the stopped stream have ended. The base implementation does nothing.
    /// </summary>
    /// <remarks>
    /// Runs before the error queue is emptied, so a command the device may refuse belongs here and
    /// not in <see cref="OnSendingInitializationCommands"/>: a refusal cannot fail the connect. Like
    /// that one, it is not called for an observing initialization.
    /// </remarks>
    private protected virtual Task OnInitializationStreamStoppedAsync(CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <summary>
    /// Runs the capability-document read during initialization, absorbing any failure.
    /// </summary>
    /// <remarks>
    /// The document is an enrichment, never a requirement: a device that cannot supply one is
    /// fully usable on its board-derived capabilities, so letting a failed read fail the whole
    /// initialization would newly refuse devices that work today. Cancellation still
    /// propagates — that is the caller's own request, not a device fault.
    /// </remarks>
    private async Task TryReadCapabilityDocumentAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ReadCapabilityDocumentAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            SafeLog(() => _logger.LogDebug(
                ex,
                "[InitializeAsync] Reading the capability document failed; keeping board-derived capabilities."));
        }
    }

    /// <summary>
    /// Asks the device for a fresh status message and waits for it to arrive, updating
    /// <see cref="Metadata"/> — including <see cref="DeviceMetadata.Health"/> — from the reply.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Health telemetry is <b>not</b> live. The device sends a status message when asked and at
    /// no other time: a connected link carries stream frames only (the firmware builds each one
    /// from four tags, none of them health), so without this call the values captured during
    /// <c>InitializeAsync</c> stay frozen for the life of the connection. Measured on an Nq1
    /// running 3.7.2: 1,587 inbound messages over 65 s, of which exactly one carried health —
    /// the one the harness explicitly asked for (issue #535).
    /// </para>
    /// <para>
    /// Cadence is deliberately the caller's, not Core's. A self-poll inside the library would
    /// contend for the operation lock against streaming and SD work, so how often "current"
    /// needs to be is a decision only the application can make.
    /// </para>
    /// <para>
    /// <b>Known limitation.</b> A status frame carries nothing saying which request it answers,
    /// so if one refresh times out and its reply arrives late, the NEXT refresh can be
    /// completed by that older frame rather than its own. The value is still a genuine device
    /// reading — just one taken before this call, bounded by the previous refresh's timeout —
    /// and this call's own reply lands moments later and updates
    /// <see cref="DeviceMetadata.Health"/> again.
    /// </para>
    /// <para>
    /// It is documented rather than worked around because the protocol offers no correlation
    /// to work around it with. The obvious heuristic — skip one frame after a timeout — makes
    /// the more common case worse: if the earlier reply never arrives at all, the next refresh
    /// would discard its OWN reply and time out too. Concurrent refreshes, which had the same
    /// shape for a different reason, are prevented outright by serializing them.
    /// </para>
    /// </remarks>
    /// <param name="timeout">
    /// How long to wait, in total. Defaults to 5 seconds when omitted, so a silent device
    /// surfaces as a <see cref="TimeoutException"/> rather than hanging the caller.
    /// <para>
    /// The deadline covers the whole operation, not just the device round-trip: waiting behind
    /// another refresh, and waiting for the request itself to be sent. <see cref="Send"/> is
    /// fire-and-forget and is <b>deferred</b> while an exclusive operation holds the device
    /// (an SD download can hold it for many minutes), so a short timeout taken during one can
    /// elapse before the device is ever asked. That is a real outcome, and the exception says
    /// only that no status arrived — pass a timeout that suits what else the device is doing.
    /// </para>
    /// </param>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <returns>A task that completes once a status message has been received and applied.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="TimeoutException">Thrown when no status message arrives in time.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    public async Task RefreshDeviceStatusAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        EnsureConnected(cancellationToken);

        var wait = timeout ?? DefaultStatusRefreshTimeout;
        if (wait <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeout), wait, "Timeout must be positive.");
        }

        // One deadline covers the whole operation: waiting for the gate, waiting for the send
        // to leave the queue, and waiting for the reply. See the timeout parameter's note.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(wait);

        try
        {
            await _statusRefreshGate.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out after {wait.TotalSeconds:0.##}s waiting for an earlier status "
                + "refresh on this device to finish.");
        }

        try
        {
            var statusTcs = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            void OnStatus(DaqifiOutMessage _) => statusTcs.TrySetResult(true);

            // Subscribed before the send, so a device that answers immediately cannot slip the
            // reply through the gap between Send() and the subscription -- the same ordering
            // WaitForChannelsPopulatedAsync relies on.
            //
            // Metadata is updated by OnStatusMessageReceived BEFORE this event is raised, so by
            // the time the wait completes the caller can read Metadata.Health and see the reply.
            _statusRefreshWaiter = OnStatus;
            try
            {
                Send(ScpiMessageProducer.GetDeviceInfo);

                try
                {
                    await statusTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // A reply landing in the same instant the deadline fires can cancel the
                    // wait even though the status DID arrive and was applied. Reporting that
                    // as a timeout would tell the caller the refresh failed while the data
                    // they asked for is sitting in Metadata.
                    if (statusTcs.Task.IsCompletedSuccessfully)
                    {
                        return;
                    }

                    throw new TimeoutException(
                        $"The device did not return a status message within {wait.TotalSeconds:0.##}s.");
                }
            }
            finally
            {
                _statusRefreshWaiter = null;
            }
        }
        finally
        {
            // Unconditional, and safe to be so only because ReleaseResources leaves this gate
            // alone — see the note there. If the gate ever starts being disposed, this release
            // has to be contained, or a teardown racing an in-flight refresh throws over the
            // top of a status that already arrived and was already applied to Metadata.
            _statusRefreshGate.Release();
        }
    }

    /// <summary>
    /// Sends <c>StopStreamData</c> and waits until no protobuf frame has arrived for
    /// <see cref="StreamStopQuietWindow"/> and the reader has since found the line empty, or for
    /// <see cref="StreamStopQuietMaximumWait"/> at most.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A board keeps streaming when its session ends without a stop: the app crashed or was
    /// killed, or the USB host let go of a board that kept its power. The next connect used to
    /// read the error queue while the frames were still arriving, and that exchange ran to its
    /// 5 s ceiling (issue #1096). Stopping first and letting the frames end puts every exchange
    /// after it on a quiet line, as on an idle board.
    /// </para>
    /// <para>
    /// The stop goes out before the error-queue drain rather than inside the setup block, so it is
    /// outside the block's <c>SYSTem:ERRor?</c> verdict: a complaint about it is popped by the
    /// drain instead. That costs nothing that was ever seen. The stop is valid whether the board
    /// streams or not, and the verdict has answered "no error" for it on every connect so far.
    /// </para>
    /// <para>
    /// Must run while <see cref="_protocolHandler"/> is <c>null</c>: only frames that arrive with
    /// no handler are timed.
    /// </para>
    /// </remarks>
    private async Task WaitForStreamToStopAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var clock = _timeProvider;
        var reader = _messageConsumer is StreamMessageConsumer<WireMessage> { IsRunning: true } running ? running : null;
        var stopSentAt = clock.GetTimestamp();
        Send(ScpiMessageProducer.StopStreaming);

        // Where the reader's count of reads stood when the window last ran out, and the frame it
        // ran out after. Null while the window is still running.
        long? readsWhenQuiet = null;
        var quietSince = 0L;

        while (true)
        {
            // Nothing is worth waiting for on a connection that has ended.
            ThrowIfInitializationOvertaken();

            // Asked before the frame time is read: the reader hands a read's frames on before it
            // reads again, so an empty read seen here comes after every frame time it left.
            var readerSawQuiet = readsWhenQuiet is { } reads && reader!.HasFinishedEmptyReadStartedAfter(reads);

            // A frame from before the stop is not news: the window starts at the stop at the
            // earliest.
            var lastFrameAt = Math.Max(stopSentAt, Volatile.Read(ref _lastUnhandledFrameTimestamp));
            var quietFor = clock.GetElapsedTime(lastFrameAt);
            var windowRanOut = quietFor >= StreamStopQuietWindow;

            // No frame for the window is only quiet if the reader was looking. A reader the host
            // stalled for longer than the window — a GC pause, a descheduled thread, a laptop
            // waking up — hands on no frames either, while the board's last ones wait unread
            // (issue #1141). So once the window runs out, a read has to begin and come back
            // empty with no newer frame. A read that began after this point and found nothing
            // means every byte sent before it was read and handed on. A consumer that is not
            // the device's own reader cannot be asked, and is trusted on the window alone, as
            // before.
            if (windowRanOut && (reader is null || (readerSawQuiet && lastFrameAt == quietSince)))
            {
                if (lastFrameAt > stopSentAt)
                {
                    SafeLog(() => _logger.LogDebug(
                        "[InitializeAsync] The device was still streaming; its frames stopped {ElapsedMs:F0}ms after the stop.",
                        clock.GetElapsedTime(stopSentAt, lastFrameAt).TotalMilliseconds));
                }

                return;
            }

            if (!windowRanOut)
            {
                readsWhenQuiet = null;
            }
            else if (readsWhenQuiet is null || lastFrameAt != quietSince)
            {
                readsWhenQuiet = reader!.ReadsStarted;
                quietSince = lastFrameAt;
            }

            if (clock.GetElapsedTime(stopSentAt) >= StreamStopQuietMaximumWait)
            {
                if (windowRanOut)
                {
                    SafeLog(() => _logger.LogWarning(
                        "[InitializeAsync] No frame for {WindowMs:F0}ms, but the reader had not found the line empty {WaitMs:F0}ms after the stop; continuing.",
                        StreamStopQuietWindow.TotalMilliseconds,
                        StreamStopQuietMaximumWait.TotalMilliseconds));
                }
                else
                {
                    SafeLog(() => _logger.LogWarning(
                        "[InitializeAsync] The device was still sending frames {WaitMs:F0}ms after the stop; continuing.",
                        StreamStopQuietMaximumWait.TotalMilliseconds));
                }

                return;
            }

            var delay = windowRanOut ? StreamStopReaderPollInterval : StreamStopQuietWindow - quietFor;
            await Task.Delay(delay, clock, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Sends <c>GetDeviceInfo</c> and waits for the device to report a channel configuration
    /// Core can use — channels, and an identity to read them by — re-sending the request
    /// periodically until one arrives or the timeout elapses.
    /// </summary>
    /// <param name="timeout">Maximum time to wait before failing.</param>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <returns>A task that completes once channels are populated.</returns>
    /// <exception cref="ChannelPopulationTimeoutException">
    /// Thrown when no channels are populated within <paramref name="timeout"/>, and when the
    /// only statuses that arrived could not identify the device. It derives from
    /// <see cref="TimeoutException"/> and carries what the device said when asked why.
    /// </exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    private async Task WaitForChannelsPopulatedAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var populatedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // What was rejected, for the failure message. Locals rather than fields: they belong to
        // this one wait, and both of the callbacks below run on the consumer
        // thread, in that order, within the same call that delivers a status message. They are
        // read once more, at the deadline, from the waiting thread and without a barrier of
        // their own: a stale read there can only cost the more precise failure message, which
        // is why they are counters and not the decision itself.
        var identifiesDevice = false;
        var rejectedCount = 0;
        var rejectedAnalogCount = 0;
        var rejectedDigitalCount = 0;
        var rejectedMissing = string.Empty;

        void OnStatusMessage(DaqifiOutMessage message)
        {
            identifiesDevice = StatusIdentifiesDevice(message);
            if (!identifiesDevice)
            {
                rejectedMissing = DescribeMissingIdentity(message);
            }
        }

        void OnPopulated(int analogCount, int digitalCount)
        {
            // Only complete on a status that actually reported channels. A status with zero
            // channels would otherwise satisfy the wait with an empty device — the exact
            // outcome this method exists to prevent.
            if (analogCount + digitalCount == 0)
            {
                return;
            }

            // The same reasoning, one step further out: a channel count is not a device
            // description. A status that cannot say which device sent it leaves the connect
            // with nothing to work from — the part number is what picks the board's channel
            // resolution and rate ceiling, and Supports() fails closed on an absent firmware
            // version, which skips the capability-document read that would have corrected
            // them. Taking such a status reports a device that is wrong about itself and says
            // nothing about being wrong (issue #922). Discard the frame and keep waiting: the
            // loop below re-asks, and a device that identifies itself on a later status is
            // still a good connect.
            if (!identifiesDevice)
            {
                rejectedCount++;
                rejectedAnalogCount = analogCount;
                rejectedDigitalCount = digitalCount;
                SafeLog(() => _logger.LogWarning(
                    "[InitializeAsync] Ignoring a status message with {AnalogCount} analog and {DigitalCount} digital channel(s) that does not identify the device ({Missing}).",
                    analogCount,
                    digitalCount,
                    rejectedMissing));
                return;
            }

            populatedTcs.TrySetResult(true);
        }

        // Installed before sending so a fast response cannot slip through the window between
        // Send() and the wait.
        var wait = new ChannelPopulationWait(OnStatusMessage, OnPopulated);
        WriteWhileInitializing(() => _channelPopulationWait = wait);
        try
        {
            // On the device's clock (issue #637). This wait is bounded by the caller's
            // timeout, which is counted in seconds, so a fake clock is what lets a test reach
            // the give-up branch without spending them.
            var clock = _timeProvider;
            var startedAt = clock.GetTimestamp();

            // Query device info – expects a protobuf response, so use plain Send()
            // now that the setup exchange has put the reader back on protobuf.
            Send(ScpiMessageProducer.GetDeviceInfo);

            // If the response arrived synchronously (e.g. the consumer thread populated the
            // channels before we reached the wait loop), short-circuit. We gate on the
            // completion source rather than _channels.Count so we only react to a status
            // received after this init began — a prior session may have left stale
            // channels behind (Disconnect does not clear them), and a fresh SYSInfoPB?
            // response always repopulates them regardless.
            if (populatedTcs.Task.IsCompleted)
            {
                return;
            }

            while (true)
            {
                var remaining = timeout - clock.GetElapsedTime(startedAt);
                if (remaining <= TimeSpan.Zero)
                {
                    ThrowIfInitializationOvertaken();

                    // Out of time. A device that answered with a status Core could not use is a
                    // different failure from one that answered nothing, and the caller can only
                    // act on it if it is told which happened — so say so here rather than fall
                    // through to the generic message below.
                    if (rejectedCount > 0 && !populatedTcs.Task.IsCompleted)
                    {
                        throw await BuildUnidentifiedStatusTimeoutAsync(
                            timeout,
                            rejectedAnalogCount,
                            rejectedDigitalCount,
                            rejectedMissing,
                            cancellationToken).ConfigureAwait(false);
                    }

                    break;
                }

                var pollDelay = remaining < ChannelPopulationPollInterval
                    ? remaining
                    : ChannelPopulationPollInterval;

                var completed = await Task.WhenAny(
                    populatedTcs.Task,
                    Task.Delay(pollDelay, clock, cancellationToken)).ConfigureAwait(false);

                if (completed == populatedTcs.Task)
                {
                    return;
                }

                // The delay elapsed (or was canceled). Honor a result that arrived in the same
                // window as cancellation rather than discarding it, then surface cancellation
                // before re-requesting.
                if (populatedTcs.Task.IsCompleted)
                {
                    return;
                }

                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfInitializationOvertaken();

                // Re-request device info: serial/CDC devices can miss the first request
                // while the port is still settling.
                Send(ScpiMessageProducer.GetDeviceInfo);
            }

            // The channels may have been populated right at the timeout boundary.
            if (populatedTcs.Task.IsCompleted)
            {
                return;
            }

            throw await BuildChannelPopulationTimeoutAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Only our own: a wait that outlived its connection must not take away the callbacks
            // of the initialization running on the next one (issue #943).
            Interlocked.CompareExchange(ref _channelPopulationWait, null, wait);
        }
    }

    /// <summary>
    /// Builds the exception for a wait that expired on status messages which reported channels
    /// and could not say which device sent them (issue #922).
    /// </summary>
    /// <remarks>
    /// The one question asked here is <c>*IDN?</c>, because its answer is the whole point: on the
    /// bench the device answered it correctly on the same connection whose status messages
    /// carried no identity at all. Saying so turns a puzzling failure into a plain one — the
    /// device knows what it is, and its status message does not say — and it is also what makes
    /// <see cref="ChannelPopulationTimeoutException.IsDeviceResponding"/> true, which it must be
    /// for a device that just sent a status.
    /// </remarks>
    private async Task<ChannelPopulationTimeoutException> BuildUnidentifiedStatusTimeoutAsync(
        TimeSpan timeout,
        int analogChannelCount,
        int digitalChannelCount,
        string missingIdentity,
        CancellationToken cancellationToken)
    {
        var keptLines = new List<string>();
        var (identity, _) = await AskOneQuestionAsync(
            ScpiMessageProducer.GetDeviceIdentity, "*IDN?", keptLines, cancellationToken).ConfigureAwait(false);
        ThrowIfInitializationOvertaken();

        var message =
            $"Device '{Name}' reported channels but never identified itself within {timeout.TotalSeconds:0.#}s. "
            + $"Its last status message carried {analogChannelCount} analog and {digitalChannelCount} digital "
            + $"channel(s), and {missingIdentity}. "
            + "Core will not report a device it cannot identify: the channel resolution, the digital channels and "
            + "the sample-rate ceiling would all be assumptions.";

        if (identity != null)
        {
            message += $" The device does know what it is — it answered *IDN? with '{identity}' — so its status "
                + "message is the problem, not the connection.";
        }

        message += " Reboot or power-cycle the device, then connect again.";

        return new ChannelPopulationTimeoutException(
            message,
            identificationReply: identity,
            rawDeviceResponse: keptLines);
    }

    /// <summary>
    /// Asks the device why the channel-population wait came up empty, and builds the exception
    /// from the answers rather than from a guess.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This runs only on the failure path, so a connect that works pays nothing for it. By the
    /// time it runs the caller has already waited out the whole timeout, so two more text
    /// queries are cheap, and they are asked on the connection that is already open.
    /// </para>
    /// <para>
    /// The old message named two causes — unresponsive, or still starting — and on the bench
    /// neither was the usual one. Reading it cost a real bench session a dead-device diagnosis,
    /// a bootloader check and a power cycle before the true cause was found (issue #911).
    /// </para>
    /// <para>
    /// The device turns out to have three states here, not two, and the measurements are in the
    /// PR. It can answer in text, which says plainly that it is responding. It can send nothing
    /// at all, which is the one case the old wording was right about. Or it can flood the
    /// connection with data that is not readable as text — 2500 lines of it in one bench run —
    /// while answering no text query. That device is emphatically not unresponsive, and saying
    /// so is the difference between looking at the stream format and looking for a dead board.
    /// </para>
    /// </remarks>
    private async Task<ChannelPopulationTimeoutException> BuildChannelPopulationTimeoutAsync(
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        var prefix = $"Device '{Name}' did not report its channel configuration within {timeout.TotalSeconds:0.#}s. ";
        var keptLines = new List<string>();

        var (identity, identityLineCount) = await AskOneQuestionAsync(
            ScpiMessageProducer.GetDeviceIdentity, "*IDN?", keptLines, cancellationToken).ConfigureAwait(false);
        ThrowIfInitializationOvertaken();

        if (identity == null && identityLineCount == 0)
        {
            // Nothing came back at all, so the original wording is the accurate one.
            return new ChannelPopulationTimeoutException(
                prefix + "The device may be unresponsive or still initializing.",
                rawDeviceResponse: keptLines);
        }

        // Something is there, so the second question is worth asking even when the first was not
        // answered: the value is the whole explanation when it is not this connection.
        var (interfaceReply, _) = await AskOneQuestionAsync(
            ScpiMessageProducer.GetStreamInterface, "STReam:INTerface", keptLines, cancellationToken).ConfigureAwait(false);
        ThrowIfInitializationOvertaken();

        int? streamInterface = int.TryParse(interfaceReply, out var parsed) ? parsed : null;

        var message = prefix + (identity != null
            ? $"The device is responding — it answered *IDN? with '{identity}' — but sent no status this "
              + "connection could read."
            : $"The device is sending data — {identityLineCount} line(s) of it arrived — but none of it "
              + "could be read as a reply, and it did not answer *IDN? in text mode. The device is not "
              + "silent; what it is sending cannot be read here.");

        if (streamInterface != null)
        {
            // Stated, not interpreted. Which interface counts as the wrong one depends on how
            // the caller connected, and the number is what a reader needs either way.
            message += $" It reports stream interface {streamInterface}, which is where it sends its "
                + "output (0 = USB, 1 = WiFi, 2 = SD card).";
        }

        return new ChannelPopulationTimeoutException(
            message,
            identificationReply: identity,
            streamInterface: streamInterface,
            unreadableResponseLines: identity == null ? identityLineCount : 0,
            rawDeviceResponse: keptLines);
    }

    /// <summary>
    /// How many plain-text lines <see cref="BuildChannelPopulationTimeoutAsync"/> keeps for the
    /// exception.
    /// </summary>
    /// <remarks>
    /// A device flooding the connection produced 2500 lines in one bench run. An exception is
    /// not the place to carry those, and the lines worth reading are few.
    /// </remarks>
    private const int ChannelPopulationTimeoutKeptLineLimit = 20;

    /// <summary>
    /// Sends one text query and returns its reply, or <c>null</c> when the device did not answer
    /// it, together with how many lines came back in all. Never throws: this runs while an
    /// exception is being built, and a failure to diagnose must not replace the failure being
    /// reported.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The reply is the last line that is not blank, is not the device echoing the query back,
    /// and is plain text. A device that has not had <c>SYSTem:ECHO -1</c> applied echoes every
    /// command, and by this point in initialization echo is off — but a device that was reset
    /// mid-session has it on again, and the echo must not be mistaken for an answer.
    /// </para>
    /// <para>
    /// The plain-text rule is not caution, it is measured. This exchange pauses the protobuf
    /// consumer, so bytes of a protobuf frame that were already in flight are read as lines of
    /// this reply, and on the bench thousands of them were. One landed after the <c>*IDN?</c>
    /// answer and was reported as the device's identity. A frame is full of bytes outside
    /// printable ASCII, and an answer to either of these two queries is not, so the rule
    /// separates them — and the line count that comes back with the reply is what tells a
    /// flooding device from a silent one.
    /// </para>
    /// </remarks>
    private async Task<(string? Reply, int LineCount)> AskOneQuestionAsync(
        IOutboundMessage<string> query,
        string echoMarker,
        List<string> keptLines,
        CancellationToken cancellationToken)
    {
        try
        {
            var lines = await ExecuteTextCommandAsync(
                () => Send(query),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            var readable = lines
                .Select(l => l.Trim())
                .Where(l => l.Length > 0 && IsPlainText(l))
                .ToList();

            foreach (var line in readable)
            {
                if (keptLines.Count >= ChannelPopulationTimeoutKeptLineLimit)
                {
                    break;
                }

                keptLines.Add(line);
            }

            var reply = readable.LastOrDefault(l => !l.Contains(echoMarker, StringComparison.Ordinal));
            return (reply, lines.Count);
        }
        catch (Exception ex)
        {
            SafeLog(() => _logger.LogDebug(ex, "[InitializeAsync] Could not ask the device '{Query}' after the channel-population wait expired.", query.Data));
            return (null, 0);
        }
    }

    /// <summary>
    /// Returns true when every character of <paramref name="line"/> is printable ASCII, which a
    /// SCPI text reply is and a fragment of a protobuf frame is not.
    /// </summary>
    private static bool IsPlainText(string line)
    {
        foreach (var c in line)
        {
            if (c < ' ' || c > '~')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Called when a status message reports a serial number, before the metadata is updated.
    /// Unlike <see cref="Metadata"/>, which keeps the last serial across a reconnect until the new
    /// board reports its own, this marks the moment the board on the current connection identified
    /// itself (owner review on #1138).
    /// </summary>
    /// <param name="serialNumber">The reported serial number, as <see cref="DeviceMetadata.SerialNumber"/> spells it.</param>
    /// <param name="readOn">
    /// The connection (<see cref="StatusConnectionStamp"/>) the status was read on, or
    /// <see langword="null"/> when it did not come through a connection's protocol handler.
    /// </param>
    internal virtual void OnSerialNumberReported(string serialNumber, int? readOn)
    {
    }

    /// <summary>
    /// Identifies the connection that is up now, for <see cref="OnSerialNumberReported"/>: a status
    /// is tagged with it when its protocol handler is built, so a status read on a connection that
    /// has since ended is told apart from one read on its replacement (Codex review on #1138).
    /// </summary>
    internal virtual int StatusConnectionStamp => 0;

    /// <summary>
    /// The connection the status being handled on this flow was read on, set by the handler
    /// <see cref="CreateStatusMessageHandler"/> builds for the length of the call.
    /// </summary>
    private static readonly AsyncLocal<int?> StatusReadOn = new();

    /// <summary>
    /// Builds the status handler for the connection that is up now: it tags every status it
    /// passes to <see cref="OnStatusMessageReceived"/> with that connection, however late the call
    /// runs (a status callback can outlive the reader's shutdown wait).
    /// </summary>
    internal Action<DaqifiOutMessage> CreateStatusMessageHandler()
    {
        var readOn = StatusConnectionStamp;
        return message =>
        {
            var previous = StatusReadOn.Value;
            StatusReadOn.Value = readOn;
            try
            {
                OnStatusMessageReceived(message);
            }
            finally
            {
                StatusReadOn.Value = previous;
            }
        };
    }

    /// <summary>
    /// Handles status messages received from the device during initialization.
    /// </summary>
    /// <param name="message">The status message from the device.</param>
    protected virtual void OnStatusMessageReceived(DaqifiOutMessage message)
    {
        // A connect waiting for the device to describe itself reads the message here, before
        // anything is applied, because the fields it has to judge -- the part number and the
        // firmware version -- are not on the ChannelsPopulated event, and Metadata cannot
        // answer for them: a status update keeps what an earlier status already set, so a
        // status carrying no identity at all would inherit the identity of the one before it.
        _channelPopulationWait?.OnStatus(message);

        if (message.DeviceSn != 0)
        {
            OnSerialNumberReported(
                message.DeviceSn.ToString(System.Globalization.CultureInfo.InvariantCulture),
                StatusReadOn.Value);
        }

        // Update device metadata
        UpdateMetadata(metadata => metadata.WithStatus(message));

        // Populate channels from the status message
        PopulateChannelsFromStatus(message);

        // The refresh waiter runs BEFORE any consumer subscriber and outside the multicast
        // event, so no third party can delay or prevent a caller of RefreshDeviceStatusAsync
        // from seeing the reply it asked for. Its own faults are contained here for the same
        // reason the classified event contains a subscriber's.
        var waiter = _statusRefreshWaiter;
        if (waiter != null)
        {
            try
            {
                waiter(message);
            }
            catch (Exception ex)
            {
                SafeLog(() => _logger.LogWarning(ex, "[RefreshDeviceStatus] waiter threw"));
            }
        }

        // Raise the classified event first so consumers that only care about status
        // messages can react before the undifferentiated MessageReceived below. A
        // misbehaving subscriber must not prevent MessageReceived from firing for this
        // frame — the consumer loop that calls in here does not retry a failed frame,
        // so an uncaught exception here would silently drop it for every other consumer.
        RaiseClassifiedEvent(StatusMessageReceived, message, nameof(StatusMessageReceived));

        // Raise event for external consumers
        DispatchMessageReceived(message);
    }

    /// <summary>
    /// Invokes a classified message event, isolating each subscriber from the others' exceptions.
    /// </summary>
    /// <remarks>
    /// <see cref="OnStatusMessageReceived"/> and <see cref="OnStreamMessageReceived"/> still have
    /// work to do after raising their classified event (the undifferentiated <see cref="MessageReceived"/>
    /// event, and for <see cref="DaqifiStreamingDevice"/> the per-channel sample decode) — an exception
    /// escaping a classified-event subscriber must not skip that remaining work for the frame, nor
    /// starve the subscribers added after it (issue #560). On the per-frame path, so the arguments
    /// are the only allocation, and only while the event has a subscriber.
    /// </remarks>
    /// <param name="handler">The event delegate to invoke, or <c>null</c> if unsubscribed.</param>
    /// <param name="message">The message to pass to subscribers.</param>
    /// <param name="eventName">The event name, for the log if a subscriber throws.</param>
    private void RaiseClassifiedEvent(EventHandler<MessageReceivedEventArgs>? handler, DaqifiOutMessage message, string eventName)
    {
        if (handler == null)
        {
            return;
        }

        EventRaiser.Raise(handler, this, new MessageReceivedEventArgs(message), eventName, LogSubscriberError);
    }

    /// <summary>
    /// Returns <c>true</c> when a status message says which device sent it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A part number and a firmware version are the two fields the rest of a connect is built
    /// on. The part number selects the board, and with it the channel resolution, the digital
    /// channel count and the sample-rate ceiling. The firmware version decides every
    /// <see cref="Supports"/> check, including the capability-document read that would replace
    /// those assumed values with the device's own.
    /// </para>
    /// <para>
    /// The serial number is deliberately not required. It only names the unit, nothing reads it
    /// to decide behaviour, and demanding it would fail a connect over a field that costs the
    /// caller a column heading.
    /// </para>
    /// </remarks>
    /// <param name="message">The status message to judge.</param>
    private static bool StatusIdentifiesDevice(DaqifiOutMessage message)
        => !string.IsNullOrWhiteSpace(message.DevicePn)
           && !string.IsNullOrWhiteSpace(message.DeviceFwRev);

    /// <summary>
    /// Names the identity fields a status message did not carry, for the failure message.
    /// </summary>
    /// <param name="message">The status message that was rejected.</param>
    private static string DescribeMissingIdentity(DaqifiOutMessage message)
    {
        var noPartNumber = string.IsNullOrWhiteSpace(message.DevicePn);
        var noFirmwareVersion = string.IsNullOrWhiteSpace(message.DeviceFwRev);

        if (noPartNumber && noFirmwareVersion)
        {
            return "no part number and no firmware version";
        }

        return noPartNumber ? "no part number" : "no firmware version";
    }

    /// <summary>
    /// Populates the device channels from a protobuf status message.
    /// </summary>
    /// <param name="message">The protobuf status message containing channel configuration.</param>
    /// <remarks>
    /// This method populates the channels from the channel counts and calibration parameters in
    /// the status message. A channel the device still reports keeps its instance, updated in
    /// place, so references a caller holds and the configuration on them survive a repeated status
    /// or a reconnect; one it no longer reports is dropped. Analog outputs, which a status never
    /// describes, are left alone.
    ///
    /// For analog channels, calibration parameters (CalM, CalB, InternalScaleM, PortRange)
    /// are extracted from the message. If there's a mismatch between the declared channel
    /// count and the available calibration data, default values are used for missing parameters.
    /// Analog channel <c>IsEnabled</c> is likewise taken from the device-reported enabled mask
    /// (field 22, <c>analog_in_port_enabled</c>) when the message carries one, so it reflects
    /// the device's own view rather than only what Core previously commanded.
    ///
    /// For digital channels, the PWM capability comes from the channel number, and
    /// <c>Direction</c> from the device-reported direction mask (field 37,
    /// <c>digital_port_dir</c>) when the message carries one.
    /// </remarks>
    public virtual void PopulateChannelsFromStatus(DaqifiOutMessage message)
    {
        if (message == null)
        {
            throw new ArgumentNullException(nameof(message));
        }

        // Update timestamp frequency if present
        if (message.TimestampFreq != 0)
        {
            TimestampFrequencyHz = message.TimestampFreq;
        }

        int analogCount;
        int digitalCount;
        IChannel[] channelsSnapshot;

        // Repopulate under the channels lock so a caller folding over a snapshot on
        // another thread (the device-level channel-management API) never observes a
        // half-cleared or torn list. The mapping itself runs inside the lock exactly as it
        // did before the extraction — it reads the current channels to reuse them in place.
        lock (_channelsLock)
        {
            var updatedChannels = new List<IChannel>();

            (analogCount, digitalCount) = _channelPopulator.Populate(message, _channels, updatedChannels);

            // Analog-output (DAC) channels are described only by the capability document —
            // the protobuf declares analog_out_port_num/_res/_range but the firmware never
            // fills them in — so a status message says nothing about them and must not be read
            // as "this device has none". Carry the modelled ones across untouched, in the same
            // order, so the membership comparison below still sees no change.
            //
            // Their lifetime is the document's: metadata is updated from this same message
            // before we get here, so a reconnect that lands this instance on a *different*
            // known board has already dropped the document it read from the previous one, and
            // the channels it described go with it rather than lingering as another board's
            // DACs.
            if (Metadata.CapabilityDocument is not null)
            {
                CarryForwardAnalogOutputChannels(_channels, updatedChannels);
            }

            // Only a change of *membership* needs handling here. A status that re-asserts a
            // different enabled mask on channels the device already had has moved the version
            // already, through those channels' own notifications — they were still subscribed
            // while Populate ran, which is why the comparison and the swap happen after it.
            //
            // Compared by reference rather than by (type, number): the populator builds a fresh
            // instance whenever it cannot reuse one, and a cache holding the instance it
            // replaced would go on delivering samples to a channel the device no longer has.
            // Identical by reference and in order means the list it just built is the list the
            // device already holds, so there is nothing to swap, re-subscribe or invalidate.
            if (MembershipChanged(_channels, updatedChannels))
            {
                foreach (var channel in _channels)
                {
                    if (channel is IChannelEnablementNotifier notifier)
                    {
                        notifier.EnablementChanged -= OnChannelEnablementChanged;
                    }
                }

                _channels.Clear();
                _channels.AddRange(updatedChannels);

                foreach (var channel in _channels)
                {
                    if (channel is IChannelEnablementNotifier notifier)
                    {
                        notifier.EnablementChanged += OnChannelEnablementChanged;
                    }
                }

                // No per-channel notification covers the set itself changing.
                Interlocked.Increment(ref _channelStateVersion);
            }

            channelsSnapshot = _channels.ToArray();
        }

        // Raise the ChannelsPopulated event with a snapshot to prevent mutations affecting
        // handlers — and outside the lock so a handler that calls back into a channel method
        // (which takes the same lock) cannot deadlock.
        //
        // The initialization waiting for these channels is told last, so whatever the handlers do
        // with them is done by the time InitializeAsync returns. Read first, because a handler may
        // start another initialization, whose wait this status does not answer.
        var wait = _channelPopulationWait;
        RaiseChannelsPopulated(channelsSnapshot, analogCount, digitalCount);
        wait?.OnPopulated(analogCount, digitalCount);
    }

    private void RaiseChannelsPopulated(IChannel[] channels, int analogCount, int digitalCount) =>
        EventRaiser.Raise(
            ChannelsPopulated,
            this,
            new ChannelsPopulatedEventArgs(Array.AsReadOnly(channels), analogCount, digitalCount),
            nameof(ChannelsPopulated),
            ReportDispatchError);

    /// <summary>
    /// Appends the analog-output channels already modelled on this device to a freshly-built
    /// channel list, preserving their instances and their order.
    /// </summary>
    private static void CarryForwardAnalogOutputChannels(
        IReadOnlyList<IChannel> existing, List<IChannel> destination)
    {
        foreach (var channel in existing)
        {
            if (channel.Type == ChannelType.AnalogOutput)
            {
                destination.Add(channel);
            }
        }
    }

    /// <summary>
    /// Brings the device's analog-output (DAC) channels into line with the capability document
    /// the device most recently reported, so they appear in <see cref="GetChannelsSnapshot"/>
    /// alongside the input channels.
    /// </summary>
    /// <remarks>
    /// The capability document is the <b>only</b> place the firmware describes its DAC
    /// channels: the protobuf status message declares
    /// <c>analog_out_port_num</c>/<c>_res</c>/<c>_range</c> but never populates them, which is
    /// why analog outputs are not built in <see cref="PopulateChannelsFromStatus"/> with
    /// everything else. <see cref="ReadCapabilityDocumentAsync"/> calls this for you; call it
    /// yourself only if you set <see cref="DeviceMetadata.CapabilityDocument"/> by hand through
    /// <see cref="UpdateMetadata"/>. With no document in hand, or on a
    /// device whose document lists no analog outputs, the channel collection is left alone.
    /// Existing instances are refreshed in place so a consumer-held reference survives a
    /// re-read.
    /// </remarks>
    /// <returns>The number of analog-output channels the device now has.</returns>
    public int SyncAnalogOutputChannelsFromCapabilities()
    {
        var document = Metadata.CapabilityDocument;
        if (document is null || document.Channels.Count == 0)
        {
            return 0;
        }

        IChannel[]? channelsSnapshot = null;
        var analogCount = 0;
        var digitalCount = 0;
        int outputCount;

        lock (_channelsLock)
        {
            var existingOutputs = new Dictionary<int, AnalogOutputChannel>();
            var retained = new List<IChannel>(_channels.Count);

            foreach (var channel in _channels)
            {
                if (channel is AnalogOutputChannel output)
                {
                    existingOutputs[output.ChannelNumber] = output;
                }
                else
                {
                    retained.Add(channel);

                    if (channel.Type == ChannelType.Analog)
                    {
                        analogCount++;
                    }
                    else if (channel.Type == ChannelType.Digital)
                    {
                        digitalCount++;
                    }
                }
            }

            var rebuiltOutputs = new List<IChannel>();
            var seenNumbers = new HashSet<int>();

            foreach (var descriptor in document.Channels)
            {
                if (descriptor.Kind != CapabilityChannelKind.AnalogOutput)
                {
                    continue;
                }

                if (descriptor.Id < 0)
                {
                    var negativeId = descriptor.Id;
                    SafeLog(() => _logger.LogWarning(
                        "[SyncAnalogOutputChannels] Device '{DeviceName}' described an analog output with a negative id ({ChannelId}); ignoring it.",
                        Name, negativeId));
                    continue;
                }

                if (!seenNumbers.Add(descriptor.Id))
                {
                    var duplicateId = descriptor.Id;
                    SafeLog(() => _logger.LogWarning(
                        "[SyncAnalogOutputChannels] Device '{DeviceName}' described analog output {ChannelId} more than once; keeping the first description.",
                        Name, duplicateId));
                    continue;
                }

                var (resolutionBits, minimumVoltage, maximumVoltage, rangeIsAssumed) =
                    ResolveAnalogOutputDescriptor(descriptor);

                if (existingOutputs.TryGetValue(descriptor.Id, out var existing))
                {
                    existing.UpdateFromCapabilities(resolutionBits, minimumVoltage, maximumVoltage, rangeIsAssumed);
                    rebuiltOutputs.Add(existing);
                }
                else
                {
                    rebuiltOutputs.Add(new AnalogOutputChannel(
                        descriptor.Id, resolutionBits, minimumVoltage, maximumVoltage, rangeIsAssumed));
                }
            }

            outputCount = rebuiltOutputs.Count;

            // Only disturb the collection when the set of output channels actually changed; a
            // re-read describing the same DACs updates them in place and raises nothing.
            var compositionChanged =
                outputCount != existingOutputs.Count ||
                !seenNumbers.SetEquals(existingOutputs.Keys);

            if (compositionChanged)
            {
                retained.AddRange(rebuiltOutputs);
                _channels.Clear();
                _channels.AddRange(retained);
                channelsSnapshot = _channels.ToArray();

                // An analog output carries no enablement notification of its own, so the set
                // changing is the only thing a cache keyed on the channel list can observe.
                Interlocked.Increment(ref _channelStateVersion);
            }
        }

        if (channelsSnapshot is not null)
        {
            // Outside the lock: a handler calling back into a channel method takes the same
            // lock. Mirrors PopulateChannelsFromStatus.
            RaiseChannelsPopulated(channelsSnapshot, analogCount, digitalCount);
        }

        return outputCount;
    }

    /// <summary>
    /// Derives the resolution and voltage range to model an analog-output channel with, falling
    /// back to <see cref="AnalogOutputChannel"/>'s NQ3 defaults for anything the document does
    /// not state or states implausibly.
    /// </summary>
    private (int ResolutionBits, double MinimumVoltage, double MaximumVoltage, bool RangeIsAssumed)
        ResolveAnalogOutputDescriptor(CapabilityChannel descriptor)
    {
        var resolutionBits = descriptor.ResolutionBits ?? AnalogOutputChannel.DefaultResolutionBits;

        if (resolutionBits is < AnalogOutputChannel.MinimumResolutionBits or > AnalogOutputChannel.MaximumResolutionBits)
        {
            var stated = resolutionBits;
            SafeLog(() => _logger.LogWarning(
                "[SyncAnalogOutputChannels] Device '{DeviceName}' reported an implausible DAC resolution ({Resolution} bits) for analog output {ChannelId}; assuming {AssumedResolution}.",
                Name, stated, descriptor.Id, AnalogOutputChannel.DefaultResolutionBits));
            resolutionBits = AnalogOutputChannel.DefaultResolutionBits;
        }

        var minimum = descriptor.RangeMinimum;
        var maximum = descriptor.RangeMaximum;

        var statedRangeIsUsable =
            minimum.HasValue && maximum.HasValue &&
            double.IsFinite(minimum.Value) && double.IsFinite(maximum.Value) &&
            Math.Abs(minimum.Value) <= AnalogOutputChannel.MaximumRangeMagnitudeVolts &&
            Math.Abs(maximum.Value) <= AnalogOutputChannel.MaximumRangeMagnitudeVolts &&
            minimum.Value < maximum.Value;

        if (statedRangeIsUsable)
        {
            return (resolutionBits, minimum!.Value, maximum!.Value, false);
        }

        if (minimum.HasValue || maximum.HasValue)
        {
            SafeLog(() => _logger.LogWarning(
                "[SyncAnalogOutputChannels] Device '{DeviceName}' reported an unusable output range ({Minimum} to {Maximum}) for analog output {ChannelId}; assuming {AssumedMinimum} to {AssumedMaximum} V.",
                Name, minimum, maximum, descriptor.Id,
                AnalogOutputChannel.DefaultMinimumVoltage, AnalogOutputChannel.DefaultMaximumVoltage));
        }

        return (
            resolutionBits,
            AnalogOutputChannel.DefaultMinimumVoltage,
            AnalogOutputChannel.DefaultMaximumVoltage,
            true);
    }

    /// <summary>
    /// Handles streaming data messages received from the device.
    /// </summary>
    /// <param name="message">The streaming message from the device.</param>
    protected virtual void OnStreamMessageReceived(DaqifiOutMessage message)
    {
        // Raise the classified event first so consumers that only care about streaming
        // frames can react before the undifferentiated MessageReceived below. See
        // RaiseClassifiedEvent for why a subscriber exception must not skip that (or, for
        // DaqifiStreamingDevice, the per-channel decode that runs after this base call).
        RaiseClassifiedEvent(StreamMessageReceived, message, nameof(StreamMessageReceived));

        // Raise event for external consumers
        DispatchMessageReceived(message);
    }

    /// <summary>
    /// Subscribes this device's inbound routing to <paramref name="consumer"/>.
    /// </summary>
    /// <remarks>
    /// Prefers <see cref="StreamMessageConsumer{T}.MessageParsed"/>, which carries the parsed
    /// message and nothing else. The public <c>MessageReceived</c> event additionally carries a
    /// snapshot of everything buffered at the time of the read, and taking that snapshot costs
    /// a copy of the wire throughput on every read of a streaming device (issue #490) — a cost
    /// this device has never had a use for. Any other consumer implementation falls back to the
    /// interface event, which behaves exactly as before.
    /// </remarks>
    /// <param name="consumer">The consumer to subscribe to.</param>
    private void AttachInboundMessages(IMessageConsumer<WireMessage> consumer)
    {
        if (consumer is StreamMessageConsumer<WireMessage> streamConsumer)
        {
            streamConsumer.MessageParsed += OnInboundMessageParsed;
            return;
        }

        consumer.MessageReceived += OnInboundMessageReceived;
    }

    /// <summary>
    /// Reverses <see cref="AttachInboundMessages"/>. Both events are detached rather than only
    /// the one that would have been attached, so a consumer that somehow carries both
    /// subscriptions cannot be left half-subscribed.
    /// </summary>
    /// <param name="consumer">The consumer to unsubscribe from.</param>
    private void DetachInboundMessages(IMessageConsumer<WireMessage> consumer)
    {
        if (consumer is StreamMessageConsumer<WireMessage> streamConsumer)
        {
            streamConsumer.MessageParsed -= OnInboundMessageParsed;
        }

        consumer.MessageReceived -= OnInboundMessageReceived;
    }

    /// <summary>
    /// Handles inbound messages from the message consumer and routes them through the protocol handler.
    /// </summary>
    /// <param name="sender">The message consumer that raised the event.</param>
    /// <param name="e">The message received event arguments.</param>
    private void OnInboundMessageReceived(object? sender, MessageReceivedEventArgs<WireMessage> e)
        => OnInboundMessageParsed(e.Message);

    /// <summary>
    /// Routes a parsed inbound message: a protobuf frame to the protocol handler, a reply line to
    /// the text exchange it was framed for.
    /// </summary>
    /// <remarks>
    /// Calls the typed <see cref="ProtobufProtocolHandler.Handle"/> entry point so streaming
    /// frames are not wrapped in a <c>GenericInboundMessage&lt;object&gt;</c> (issue #490).
    /// A line goes to the capture it carries rather than to whichever exchange is current, so a
    /// line framed for one exchange can never be counted as another's (issue #900).
    /// </remarks>
    /// <param name="message">The parsed message.</param>
    internal void OnInboundMessageParsed(IInboundMessage<WireMessage> message)
    {
        var wire = message.Data;
        if (wire.Frame is { } frame)
        {
            var handler = _protocolHandler;
            if (handler == null)
            {
                // Dropped, as before, but noted: a board that is still streaming from an earlier
                // session is what InitializeAsync has to wait out before it reads the error queue
                // (issue #1096).
                Volatile.Write(ref _lastUnhandledFrameTimestamp, _timeProvider.GetTimestamp());
                return;
            }

            handler.Handle(frame);
            return;
        }

        if (wire.Line is { } line)
        {
            wire.Capture?.Deliver(line);
        }
        else if (wire is WireMessage.TornFrame torn)
        {
            OnTornFrame(torn.AnalogCount);
        }
    }

    internal virtual void OnTornFrame(int analogCount) { }
}

