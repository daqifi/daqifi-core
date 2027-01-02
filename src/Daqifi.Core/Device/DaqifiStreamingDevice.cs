using Daqifi.Core.Channel;
using Daqifi.Core.Communication;
using Daqifi.Core.Communication.Consumers;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device.Capabilities;
using Daqifi.Core.Device.Diagnostics;
using Daqifi.Core.Device.Internal;
using Microsoft.Extensions.Logging;
using Daqifi.Core.Device.Network;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Firmware;
using Daqifi.Core.Internal;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using static Daqifi.Core.Internal.DiagnosticGuard;

namespace Daqifi.Core.Device;

/// <summary>
/// Represents a DAQiFi device that supports data streaming functionality.
/// Extends the base DaqifiDevice with streaming-specific operations.
/// </summary>
public class DaqifiStreamingDevice : DaqifiDevice, IStreamingDevice, IDeviceIdentification, IPulseMeasurement, IAdcCalibrationBackup, ILiveSampleSource, INetworkConfigurable, IWifiLinkStatusProvider, ISdCardOperations, IWifiChipInfoProvider, IDeviceDiagnostics, IDeviceOperationHost, ISdCardOperationHost, IAdcCalibrationBackupHost, IWakeHost, IStreamingSessionHost, IConsoleKeepAliveHost, IStreamStallHost
{
    /// <summary>
    /// Shortest time <see cref="StartStreamingAsync"/> gives the device to send its first stream
    /// frame before it asks the device why it has not. Covers a fast stream's first frame with
    /// room for host-side scheduling jitter.
    /// </summary>
    private const double MinStartConfirmationMs = 150;

    /// <summary>
    /// Longest that wait, whatever the rate. A 1 Hz stream has not necessarily failed after two
    /// seconds, but a caller must not be made to wait three sample periods for a start either;
    /// the cost of asking early is one text exchange on a stream that was going to be slow
    /// anyway.
    /// </summary>
    /// <remarks>
    /// Measured on the bench NQ1 at firmware 3.8.0, two analog channels, as the time
    /// <see cref="StartStreamingAsync"/> itself takes: 10–23 ms at 100 Hz and above, 213 ms at
    /// 10 Hz. Those starts see their first frame immediately and never reach the queue read. A
    /// 1 Hz start does not: the device's first frame took longer than this bound, so such a
    /// start spends the full budget and then one <c>SYSTem:ERRor?</c> exchange, finds the queue
    /// clean, and carries on — about 2.7 s in all, on top of the capability read. Raising the
    /// bound to cover 1 Hz would buy that one case a faster start and cost every genuinely dead
    /// start a slower diagnosis, which is the case this exists for.
    /// </remarks>
    private const double MaxStartConfirmationMs = 2000;

    /// <summary>
    /// How often <see cref="WaitForStreamFrameAsync"/> looks for the first frame.
    /// </summary>
    private static readonly TimeSpan StartConfirmationPollInterval = TimeSpan.FromMilliseconds(10);

    /// <summary>
    /// How many <c>SYSTem:ERRor?</c> queries <see cref="StartStreamingAsync"/> will spend
    /// looking for a refusal of the start. Far below <see cref="DaqifiDevice.DrainErrorQueueAsync"/>'s
    /// own default: this runs on a device that may yet begin streaming, so the exchange count is
    /// bounded tightly rather than generously. A device that another client uses can refuse six
    /// commands of one start, and the last reply says that the queue is empty.
    /// </summary>
    private const int StartConfirmationErrorQueueReads = 7;

    /// <summary>
    /// How often a device that gave no readable answer is asked whether it is streaming.
    /// </summary>
    private const int StreamingStateQueryAttempts = 2;

    /// <summary>
    /// How long to wait for the device to say whether it is streaming after a start. The firmware
    /// reads a flag held in RAM, so this only needs to cover the round trip.
    /// </summary>
    private static readonly TimeSpan StartedStateResponseTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long to wait for the first answer after a stop. The firmware answers nothing until the
    /// stop has finished, and gives itself 5 s to close an SD log, plus 0.2 s for its encoder and
    /// 0.5 s to flush USB. Not shortened when no log is known to be open here: another connection
    /// may have opened one.
    /// </summary>
    private static readonly TimeSpan StoppedStateResponseTimeout = TimeSpan.FromSeconds(7);

    /// <summary>
    /// How long to wait for an answer to the query sent behind a reboot to an idle device. A
    /// device that refuses answers at once; the acknowledgement today's firmware writes first was
    /// measured at 23 ms over USB (FW 3.9.1).
    /// </summary>
    private static readonly TimeSpan RebootResponseTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How long the reader is left decoding frames after a stop, before the device is asked
    /// anything: frames already on their way would otherwise be read as reply lines. Measured over
    /// USB (FW 3.9.1, 100 and 1000 Hz), the last one lands within 25 ms of the stop.
    /// </summary>
    private static readonly TimeSpan StoppedStreamSettleDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Safety cap on the <c>SYSTem:ERRor?</c> queries that empty the queue before a reboot, so the
    /// entry the query behind the reboot pops is the reboot's own.
    /// </summary>
    private const int RebootErrorQueueDrainCap = 16;

    /// <summary>
    /// Counts the connections this device has had: moved each time one ends. A reboot reads it
    /// before it waits for exclusive access and sends nothing once it has moved, so a board that
    /// replaced the checked one is never reset (owner review on #1172).
    /// </summary>
    private int _connectionGeneration = 1;

    /// <summary>
    /// Held while the reboot checks <see cref="_connectionGeneration"/> and sends, and while the
    /// generation moves, so no connection can end between the check and the send that picks the
    /// producer to send on (owner review on #1172).
    /// </summary>
    /// <remarks>
    /// A leaf lock, held briefly: the sends under it only queue onto the producer, and the move
    /// takes nothing else. A replacement cannot get a producer of its own until the old
    /// connection's end, and its own connect, have each moved the generation, so a send whose
    /// check passed under this lock went to the connection the reboot started on.
    /// </remarks>
    private readonly Lock _connectionGenerationGate = new();

    /// <summary>
    /// What <see cref="StartStreamingAsync"/>'s last capability read left behind: the document it
    /// put in <see cref="DeviceMetadata.CapabilityDocument"/> and how many analog inputs were
    /// enabled when it was read. <c>null</c> before the first read.
    /// </summary>
    /// <remarks>
    /// The device computes its rate cap for the set enabled at the moment of the read, so the
    /// inputs say whether the cap still describes the device — see
    /// <see cref="RefreshSampleRateCapAsync"/>. The document is kept beside it because any other
    /// read (initialization on a reconnect, or a caller's own
    /// <see cref="DaqifiDevice.ReadCapabilityDocumentAsync"/>) replaces the cap without updating
    /// the inputs; a record left describing a larger set than the cap was read for would then
    /// wave through a start the cap no longer covers. When the metadata holds a different
    /// document from the one recorded here, the record is about a cap that is gone.
    /// </remarks>
    private CapabilityRead? _lastCapabilityRead;

    /// <summary>
    /// How many capability reads one start makes while the channel set keeps changing under them.
    /// </summary>
    private const int MaxCapabilityReadsPerStart = 3;

    private sealed record CapabilityRead(CapabilityDocument? Document, HashSet<int> AnalogInputs, bool StreamsToSdCard);

    /// <summary>
    /// Raised when a stream frame or its analog payload was withheld from consumers. For
    /// <see cref="StreamFrameDiscardReason.InvalidAnalogData"/> the digital part, if present,
    /// still reaches both the raw and decoded events without the damaged analog data.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Suppressing a bad frame is the right thing to do, but doing it invisibly is not: a
    /// consumer counting samples or reconciling against the device's own frame count needs to
    /// tell "Core dropped a bad frame" apart from "the device sent nothing". This event, and the
    /// running <see cref="DiscardedStreamFrameCount"/>, are that signal.
    /// </para>
    /// <para>
    /// A subscriber exception is caught and traced rather than propagated, so a misbehaving
    /// handler cannot disturb the frame that follows.
    /// </para>
    /// </remarks>
    public event EventHandler<StreamFrameDiscardedEventArgs>? StreamFrameDiscarded;

    /// <summary>
    /// Raised once for each stream frame Core has decoded, after the last
    /// <see cref="IChannel.SampleReceived"/> it raised for that frame. The event carries the
    /// frame's time and every sample published from it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A frame becomes one <see cref="IChannel.SampleReceived"/> per enabled channel with a value
    /// in it, and nothing in those says which is the last of a frame. This is that signal: a
    /// consumer that builds one record per time point can do it here, without predicting how many
    /// samples Core will publish.
    /// </para>
    /// <para>
    /// Raised on the message-consumer thread, the thread that raises
    /// <see cref="IChannel.SampleReceived"/>, with no lock held. A frame that raises nothing:
    /// one withheld in full (see <see cref="StreamFrameDiscarded"/>), one that could not be
    /// decoded (see <see cref="DecodeFailureCount"/>), one with no analog or digital payload,
    /// any frame that arrives while the device is not streaming, and a frame whose streaming
    /// session ended while it was being delivered: a handler that stops streaming, or stops and
    /// starts again, from inside a callback for that frame gets nothing more of it, its remaining
    /// <see cref="IChannel.SampleReceived"/> included. A frame whose enabled channels
    /// had no value in it is still raised, with no samples, and one on which a
    /// <see cref="IChannel.SampleReceived"/> handler threw is still raised, with all of them.
    /// </para>
    /// <para>
    /// Each subscriber is called on its own. An exception it throws is caught and traced, and
    /// neither the other subscribers nor the next frame see it.
    /// </para>
    /// </remarks>
    public event EventHandler<StreamFrameDecodedEventArgs>? StreamFrameDecoded;

    /// <summary>
    /// Raised once for each change Core records to a channel's state when a channel command goes
    /// out to the device: a channel enabled or disabled, a DIO direction, PWM enabled or disabled,
    /// a PWM duty cycle, or the PWM frequency.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Core records a command's state when the command goes out, not when it is called. A command
    /// sent while another caller's exclusive operation holds the device is held back, and goes out
    /// later; this event is how a caller knows that moment. The args carry the state the change
    /// went to, captured as it was recorded (see <see cref="ChannelStateChangedEventArgs"/>).
    /// </para>
    /// <para>
    /// The event follows the actual send, so wait for it rather than for anything else. A command
    /// that goes out at once is raised before the call returns, unless another thread is raising
    /// changes at that moment (see below). A held-back command usually goes out as the operation
    /// it waited behind ends, before that operation's <c>RunExclusiveAsync</c> call returns. But
    /// one operation sends only a bounded number of held-back messages as it ends; the rest go out
    /// in a later flush that takes its turn on the device like any operation, behind any already
    /// waiting, so a command far back in a long backlog can be raised after that call has
    /// returned, and after other operations have run.
    /// </para>
    /// <para>
    /// Raised once per change, and only for a real change: a command that sets what Core already
    /// records raises nothing, and one command that changes several channels (such as
    /// <see cref="IStreamingDevice.DisableAllChannels"/>) raises once for each channel that
    /// changed. A command that is dropped, refused by the device as it arrives (a channel enable
    /// that lands while the device is acquiring), or not sent at all changes nothing and raises
    /// nothing. Changes Core learns from the device's status message, and the PWM reset when a
    /// connection ends, are not commands and raise nothing.
    /// </para>
    /// <para>
    /// Raised with no lock held, in the order the changes were recorded, one at a time: a change
    /// recorded on another thread while a handler runs is raised after that handler returns, on
    /// the thread that was raising. A held-back command is raised on the thread that sends it as
    /// an operation ends, while the device is still held, so a handler must not block waiting for
    /// another device operation. A handler can send channel commands; their changes are raised
    /// after it returns.
    /// </para>
    /// <para>
    /// Each subscriber is called on its own. An exception it throws is caught and traced, and
    /// neither the other subscribers nor the command see it.
    /// </para>
    /// </remarks>
    public event EventHandler<ChannelStateChangedEventArgs>? ChannelStateChanged;

    /// <summary>
    /// Gets the number of stream frames withheld in whole or in part since the current streaming
    /// session began. A healthy stream on firmware without the device-side defects leaves it at
    /// zero; on firmware 3.7.2 it is typically one, for the malformed leading frame.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Reset whenever a streaming session begins, so it describes the current session — that
    /// includes a session started by a raw <c>SYSTem:StartStreamData</c> through
    /// <see cref="Send{T}"/>, not only by <see cref="StartStreaming"/>.
    /// </para>
    /// <para>
    /// Every drop is counted whether or not anyone is subscribed to
    /// <see cref="StreamFrameDiscarded"/>, so a consumer that subscribes after streaming has
    /// begun will see a total larger than the number of events it received. Read inside a
    /// <see cref="StreamFrameDiscarded"/> handler, the count already includes the frame being
    /// reported.
    /// </para>
    /// </remarks>
    public long DiscardedStreamFrameCount => _frameDecoder.DiscardedStreamFrameCount;

    /// <summary>
    /// Gets the number of streaming frames that went wrong since the current streaming session
    /// began: the frame could not be decoded, or an <see cref="IChannel.SampleReceived"/> handler
    /// threw on it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A frame counts once, however many handlers threw on it. One that could not be decoded is
    /// discarded. One on which a handler threw is not: every other subscriber gets all its samples.
    /// </para>
    /// <para>
    /// Per-frame decoding is deliberately best-effort — a single malformed frame must never tear
    /// down the stream — but that isolation used to be completely silent (issue #378): a decode
    /// that failed on every frame produced zero samples and zero diagnostics, indistinguishable
    /// from a device sending nothing. This counter is the cheap always-on version of that
    /// signal; <see cref="DaqifiDevice.ErrorOccurred"/> carries the exception behind it.
    /// </para>
    /// <para>
    /// Reset by <see cref="StartStreaming"/>, so it describes the current session: a frame that was
    /// still being delivered when a new session began counts for neither, and is not reported. A
    /// healthy stream leaves it at zero.
    /// </para>
    /// </remarks>
    public long DecodeFailureCount => _frameDecoder.DecodeFailureCount;

    /// <summary>
    /// Gets a value indicating whether the device is currently streaming data.
    /// </summary>
    /// <remarks>
    /// Goes false when the connection ends, by a disconnect or a lost link, as well as when the
    /// stream is stopped.
    /// </remarks>
    public bool IsStreaming => _session.IsStreaming;

    /// <summary>
    /// Gets or sets the streaming frequency in Hz (samples per second). The value is
    /// validated against the device's advertised maximum sampling rate
    /// (<see cref="DeviceCapabilities.MaximumSampleRateHz"/>) so a silently-wrong rate never
    /// reaches the hardware — consistent with the client-side guards Core already applies
    /// to PWM (#306) and channel bounds (#300).
    /// </summary>
    /// <remarks>
    /// A new device object starts at 100 Hz. On firmware v3.9.0 and newer
    /// (<see cref="DeviceFeature.StoredSampleRateQuery"/>), initialization replaces that with
    /// the rate the device has stored — the one another client, an SD log, or an earlier session
    /// last started it at — so this reports the device's rate rather than Core's guess (#960).
    /// That happens only while no rate has been chosen on this object: once it is set here or a
    /// stream is started, the chosen rate stands, and an automatic reconnect resumes at it whatever
    /// the device reports. A device that has not been started since power-up reports a 1 Hz
    /// placeholder, which is not adopted: the 100 Hz default stands for it, as it does below
    /// v3.9.0, where the device cannot be asked. A 1 Hz that somebody did start at is adopted; the
    /// capability document tells the two apart. A stored rate was accepted for the stream that set
    /// it, so while the rate is still the inherited one, an SD log start lowers it to the most the
    /// device says the card can take before sending it, or to 100 Hz when the device does not
    /// say; a chosen rate is sent as it is.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when the value is less than 1 or greater than the device's maximum sampling rate.
    /// </exception>
    public int SampleRateHz
    {
        get => _session.SampleRateHz;
        set => _session.SampleRateHz = value;
    }

    /// <summary>
    /// Gets the highest streaming frequency in Hz this device can actually sustain with the
    /// channels it has enabled right now.
    /// </summary>
    /// <remarks>
    /// Deliberately separate from the <see cref="SampleRateHz"/> setter's own validation,
    /// which stays on the absolute board ceiling: this figure moves with the channel set, and a
    /// setter that rejected against it would fail a perfectly reasonable
    /// "set the rate, then enable the channels" ordering. Nothing needs to be called to have it
    /// applied — <see cref="StartStreaming"/> lowers the rate to this figure itself, so a rate
    /// above it can no longer reach the device. The device computes the figure for the inputs that are
    /// on when it is asked, so after some are switched off it can be lower than need be:
    /// <see cref="StartStreamingAsync"/> then asks again if the rate would be lowered.
    /// <see cref="StartStreaming"/> cannot, so call
    /// <see cref="DaqifiDevice.ReadCapabilityDocumentAsync"/> before it.
    /// </remarks>
    public int CurrentMaximumSampleRateHz => SampleRateCap.ComputeForDevice(this);

    /// <summary>
    /// Adopts the rate the device reported it has stored, unless a rate has been chosen on this
    /// device; see <see cref="SampleRateHz"/>.
    /// </summary>
    internal override void OnStoredStreamingRateRead(int rateHz, bool? rateConfigured) =>
        _session.TryAdoptStoredFrequency(rateHz, rateConfigured);

    /// <summary>
    /// Gets a value indicating whether the device is currently logging data to the SD card.
    /// </summary>
    /// <remarks>
    /// A logging session is also a stream, so <see cref="IsStreaming"/> is <c>true</c> whenever
    /// this is. It goes false when the session ends, by <see cref="StopSdCardLoggingAsync"/>,
    /// <see cref="StopStreaming"/>, or a stop command sent any other way, including the one
    /// <see cref="DaqifiDevice.InitializeAsync"/> sends. It also goes false when the connection
    /// ends, by a disconnect or a lost link: this object then knows nothing of what the device is
    /// doing, although nothing has told the device to stop.
    /// </remarks>
    public bool IsLoggingToSdCard => _session.IsLoggingToSdCard;

    /// <summary>
    /// Gets a value indicating whether the last SD card log of this object is known to have ended
    /// before its stop, so the file holds less than the time between the start and the stop.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The device ends a log by itself when it loses its card, for example after a write error. It then
    /// streams to USB instead, or stops, and does not tell the program. Core finds out at the stop: from
    /// samples that came over this connection during the log, or from the answer to the question that
    /// <see cref="StopSdCardLoggingAsync"/> and <see cref="StopStreaming"/> ask first. It is
    /// <c>true</c> too when another program ended the log.
    /// </para>
    /// <para>
    /// <c>false</c> is no proof that the log is complete: the device can fail to answer, and a log that
    /// goes on in a new file after a write error has not ended, although it has a gap there. Data that is
    /// lost that way shows in <see cref="Diagnostics.StreamStats.SdDroppedBytes"/>, also after the stop. A
    /// new log and the end of the connection set this back to <c>false</c>.
    /// </para>
    /// </remarks>
    public bool LastSdCardLogEndedEarly => SdCardLogEndedEarly;

    /// <summary><see cref="LastSdCardLogEndedEarly"/>. A seam for a test double that has no device.</summary>
    internal virtual bool SdCardLogEndedEarly => _sdCardOperations.LastLogEndedEarly;

    /// <summary>
    /// Gets a value indicating whether the device is connected over USB (serial transport).
    /// The SD card and the WiFi/LAN module share one SPI bus, so this decides how every SD
    /// operation prepares that bus, what a silent transport means to a file transfer, and
    /// whether SD logging can be started at all.
    /// </summary>
    /// <remarks>
    /// Asks the transport (<see cref="IStreamTransport.IsUsbConnection"/>) rather than testing its
    /// concrete type, so a custom <see cref="IStreamTransport"/> over a USB link gets the right
    /// answer by overriding that member. <c>false</c> when the device has no transport.
    /// </remarks>
    public virtual bool IsUsbConnection => Transport?.IsUsbConnection == true;

    /// <summary>
    /// Gets the most recently retrieved list of files on the SD card.
    /// </summary>
    public IReadOnlyList<SdCardFileInfo> SdCardFiles => _sdCardOperations.SdCardFiles;

    /// <inheritdoc />
    public event EventHandler<LowSdSpaceWarningEventArgs>? LowSdSpaceWarning;

    /// <summary>
    /// Raised while streaming when the device-clock delta between two consecutive frames
    /// indicates dropped samples (a real gap in the device's stream, distinct from host-side
    /// arrival jitter). Fires once per detected gap, on the decode thread, carrying the outage
    /// duration and the timestamp of the first frame after the gap. See <see cref="TimestampGapDetector"/>.
    /// </summary>
    public event EventHandler<TimestampGapEventArgs>? GapDetected;

    /// <summary>
    /// Raised when a running stream has sent no frame for <b>5 seconds or 20 sample periods</b>,
    /// whichever is longer, while the connection stays open. That is the state a link that went mute
    /// leaves: no read or write fails, so <see cref="DaqifiDevice.State"/> stays connected and
    /// <see cref="IsStreaming"/> stays <c>true</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Raised once for each silence, up to about a second late, and followed by
    /// <see cref="StreamResumed"/> when frames arrive again. It only reports: the connection and the
    /// stream are left as they are, and what to do about them is the caller's choice. A stream that is
    /// stopped, or whose connection ends, raises neither event any more.
    /// </para>
    /// <para>
    /// It covers a live stream that was started through this object, also one that never sends its
    /// first frame. It says that no frame arrived on this connection, and not why: a stream with no
    /// enabled channel, or one the caller routed to another interface, is silent here too. An SD card
    /// log is not covered, because its samples do not come to this machine.
    /// </para>
    /// <para>
    /// Both events are raised on a thread pool thread. An exception a subscriber throws is caught and
    /// traced.
    /// </para>
    /// </remarks>
    public event EventHandler<StreamSilenceEventArgs>? StreamStalled;

    /// <summary>
    /// Raised once when frames arrive again after <see cref="StreamStalled"/>, up to about a second
    /// late. The args carry how long the stream was silent.
    /// </summary>
    /// <inheritdoc cref="StreamStalled" path="/remarks"/>
    public event EventHandler<StreamSilenceEventArgs>? StreamResumed;

    /// <summary>
    /// Initializes a new instance of the <see cref="DaqifiStreamingDevice"/> class with no transport.
    /// </summary>
    /// <remarks><inheritdoc cref="DaqifiDevice(string)" path="/remarks/node()"/></remarks>
    /// <param name="name">The name of the device.</param>
    protected DaqifiStreamingDevice(string name)
        : this(name, logger: null)
    {
    }

    /// <inheritdoc cref="DaqifiStreamingDevice(string)"/>
    /// <param name="name">The name of the device.</param>
    /// <param name="logger">Logger for device diagnostics; a no-op logger is used when null.</param>
    protected DaqifiStreamingDevice(string name, ILogger? logger)
        : base(name, logger)
    {
        InitializeStreamingDevice();
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DaqifiStreamingDevice"/> class with a transport.
    /// </summary>
    /// <param name="name">The name of the device.</param>
    /// <param name="transport">The transport for device communication.</param>
    /// <param name="logger">Optional logger for device diagnostics; a no-op logger is used when null.</param>
    public DaqifiStreamingDevice(string name, IStreamTransport transport, ILogger? logger = null)
        : base(name, transport, logger)
    {
        InitializeStreamingDevice();
    }

    private void InitializeStreamingDevice()
    {
        // Built here rather than in field initializers because each needs `this` as its host,
        // which a field initializer cannot reference. Every constructor routes through this
        // method, so they are always in place before the device is handed to a caller.
        //
        // The session controller is built first because IsStreaming and SampleRateHz now
        // read through it, and both the default-rate assignment at the bottom of this
        // method and anything a collaborator's constructor might read would otherwise find it
        // null.
        _session = new StreamingSessionController(this);

        _frameDecoder = new StreamFrameDecoder(this);
        _liveSampleStream = new LiveSampleStream(this);
        _channelControl = new ChannelControlOperations(this);
        _administration = new DeviceAdministrationOperations(this);
        _pulseMeasurement = new PulseMeasurementOperations(this);
        _calibrationBackup = new AdcCalibrationBackupOperations(this);
        _wake = new WakeOperations(this);
        _networkOperations = new NetworkConfigurationOperations(this);
        _wifiLinkStatusOperations = new WifiLinkStatusOperations(this);
        _sdCardOperations = new SdCardOperations(this);
        _wifiChipInfoOperations = new WifiChipInfoOperations(this);
        _diagnosticsOperations = new DeviceDiagnosticsOperations(this);

        _session.SetDefaultFrequency(StreamingSessionController.CoreDefaultFrequencyHz);

        _stallWatch = new StreamStallWatch(this);

        _consoleKeepAlive = new ConsoleKeepAlive(this);
        _consoleKeepAliveInterval = Transport is TcpStreamTransport
            ? DefaultTcpConsoleKeepAliveInterval
            : TimeSpan.Zero;
    }

    /// <summary>
    /// Routes the stream to USB, as part of the commands <see cref="DaqifiDevice.InitializeAsync"/>
    /// uses to put the device into a known state.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The firmware keeps the stream interface it was last given, across sessions. A device a
    /// WiFi session left on <c>SYSTem:STReam:INTerface 1</c> still sends everything over WiFi,
    /// so a USB connect receives nothing — not even the status reply the connect waits for. The
    /// command therefore has to go out with the rest of the setup block, before the device is
    /// asked to describe itself, or the connect times out before the routing is ever repaired
    /// (#897).
    /// </para>
    /// <para>
    /// The command writes global stream state, so the base class does not call this at all for
    /// an observing initialization (#385). A connection that is not USB has nothing to route.
    /// </para>
    /// </remarks>
    private protected override void OnSendingInitializationCommands()
    {
        if (IsUsbConnection)
        {
            Send(ScpiMessageProducer.SetStreamInterface(StreamInterface.Usb));
        }
    }

    /// <summary>
    /// Firmware before 3.2.0 cannot choose where a stream goes: it sends it over every link. So it has
    /// nothing to route, and a connect must go on, or nobody could update such a board. The command
    /// and its question came together, so a device that does not know the question does not know the command.
    /// </summary>
    private protected override async Task<bool> LacksOptionalInitializationCommandAsync(CancellationToken cancellationToken)
    {
        if (!IsUsbConnection)
        {
            return false;
        }

        using var scope = EndExchangesOn(FinalReply.ErrorQueueEntry);

        // The setup has read one error. A second one would be another command that was refused, and its
        // entry would pass for the answer to the question below.
        var rest = ErrorQueueVerdict.Read(await ExecuteTextCommandAsync(
            () => Send(ScpiMessageProducer.GetSystemError),
            cancellationToken: cancellationToken).ConfigureAwait(false));
        if (!rest.Answered || rest.IsRefusal)
        {
            return false;
        }

        var lines = await ExecuteTextCommandAsync(
            () =>
            {
                Send(ScpiMessageProducer.GetStreamInterface);
                Send(ScpiMessageProducer.GetSystemError);
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return ErrorQueueVerdict.Read(lines).ErrorCode == UndefinedHeaderErrorCode
            && !lines.Any(line => int.TryParse(line.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _));
    }

    /// <summary>
    /// How long a connect waits for a card that is busy to be switched off. It then goes on; a live
    /// stream is refused until the card is off.
    /// </summary>
    private static readonly TimeSpan SdLoggingOffConnectLimit = TimeSpan.FromSeconds(1.5);

    /// <summary>How long a start waits for the same.</summary>
    private static readonly TimeSpan SdLoggingOffStartLimit = TimeSpan.FromSeconds(5);

    /// <summary>How long to wait before a busy card is asked again.</summary>
    private static readonly TimeSpan SdLoggingOffRetryDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Switches SD logging off on a USB connect, so the board does not keep the state of a session
    /// that ended during an SD recording or an SD download.
    /// </summary>
    /// <remarks>
    /// With SD logging on, the next live stream is written over the last recording, or refused by
    /// firmware from 3.10.0 on; see <see cref="StreamingSessionController"/>. A board that records to
    /// its card with no computer loses nothing more by this: the stop before it has ended the
    /// recording already.
    /// </remarks>
    private protected override async Task OnInitializationStreamStoppedAsync(CancellationToken cancellationToken)
    {
        // The state is the last thing asked for, and either value of it is the answer. Firmware that
        // refuses the question sends no such line, and the exchange waits out its window as before.
        using (EndExchangesOn(FinalReply.SdState))
        {
            await SwitchSdLoggingOffAndConfirmAsync(SdLoggingOffConnectLimit, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Asks the device which pins have PWM running. It keeps PWM running when only the link ends, and
    /// Core records PWM as off then.
    /// </summary>
    /// <remarks>
    /// Never fails the connect: without a usable answer PWM stays recorded as off, as it was before
    /// Core asked.
    /// </remarks>
    private protected override async Task OnDeviceDescribedAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            using (EndExchangesOn(FinalReply.ErrorQueueEntry))
            {
                await _channelControl.ReadPwmEnabledAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            SafeLog(() => DiagnosticsLogger.LogDebug(
                ex, "[InitializeAsync] Could not ask the device which pins have PWM running; they are recorded as off."));
        }
    }

    /// <summary>
    /// Switches SD logging off and asks the device whether it is, again and again while it is not,
    /// unless that is known already. Not for a device that is streaming.
    /// </summary>
    /// <remarks>
    /// The firmware refuses to switch the card off while it sends a file, and the only thing that
    /// says so where Core can act on it is the state it reports afterwards. Firmware that does not
    /// know the question (before 3.5.0) is taken at its word that it knows no such state.
    /// </remarks>
    /// <param name="limit">How long to go on asking.</param>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    private async Task SwitchSdLoggingOffAndConfirmAsync(TimeSpan limit, CancellationToken cancellationToken)
    {
        var startedAt = Clock.GetTimestamp();
        while (_session.SdCardDoubt is { } doubt)
        {
            var lines = await ExecuteTextCommandAsync(
                () =>
                {
                    Send(ScpiMessageProducer.DisableStorageSd);
                    Send(ScpiMessageProducer.GetStorageSdEnabled);
                },
                cancellationToken: cancellationToken).ConfigureAwait(false);

            var answer = lines.LastOrDefault(line => line.Trim() is "0" or "1")?.Trim();
            var unknownToDevice = answer == null && lines.Any(line =>
                ScpiResponseClassifier.TryExtractErrorCode(line, out var code) && code == UndefinedHeaderErrorCode);
            if (answer == "0" || unknownToDevice)
            {
                _session.EndSdCardDoubt(doubt);
                return;
            }

            if (Clock.GetElapsedTime(startedAt) >= limit)
            {
                break;
            }

            await Task.Delay(SdLoggingOffRetryDelay, Clock, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The SCPI error of a command the firmware could not carry out, for whatever reason.</summary>
    private const int ExecutionErrorCode = -200;

    /// <summary>The SCPI error of a command that the state of the device rules out.</summary>
    private const int SettingsConflictErrorCode = -221;

    /// <summary>
    /// Does <see cref="SwitchSdLoggingOffAndConfirmAsync"/> ahead of a start, and leaves the error
    /// queue without the refusals, also of what came before it, which the start would otherwise be
    /// blamed for. One operation, so
    /// that a start another caller sends meanwhile goes out once the answer is there.
    /// </summary>
    private Task SwitchSdLoggingOffBeforeStartAsync(CancellationToken cancellationToken) =>
        _session.SdCardDoubt == null
            ? Task.CompletedTask
            : RunExclusiveAsync(
                async token =>
                {
                    if (!_session.CanSettleSdCardDoubt())
                    {
                        // Settled, or an SD log started, while this waited for its turn. No start goes
                        // out while this holds the device, so what is true here stays true. A question
                        // would read the samples of a stream as its answer.
                        return;
                    }

                    await SwitchSdLoggingOffAndConfirmAsync(SdLoggingOffStartLimit, token).ConfigureAwait(false);
                    await DrainErrorQueueAsync(cancellationToken: token).ConfigureAwait(false);
                },
                cancellationToken);

    void IStreamingSessionHost.ReportSdCardInDoubt(Exception refusal, bool startWasHeldBack)
    {
        if (startWasHeldBack)
        {
            // Nobody is waiting for that start any more.
            RaiseDeviceError(DeviceErrorSource.Unknown, refusal);
        }

        // So that the next start finds it settled. A synchronous start cannot ask the device. Not as
        // part of the operation a held-back start is replayed from, which is about to end.
        _ = CallerContextFree.Run(async () =>
        {
            try
            {
                await SwitchSdLoggingOffBeforeStartAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                SafeTrace(() => $"[{nameof(StartStreaming)}] Could not switch SD logging off: {ex.Message}");
            }
        });
    }

    Task IStreamingSessionHost.SwitchSdLoggingOffBeforeStartAsync(CancellationToken cancellationToken) =>
        SwitchSdLoggingOffBeforeStartAsync(cancellationToken);

    /// <summary>
    /// Starts streaming data from the device at the configured frequency, lowered first to what
    /// the enabled channel set can sustain (<see cref="CurrentMaximumSampleRateHz"/>).
    /// </summary>
    /// <remarks>
    /// The cap is applied from the figures the device has already reported. Prefer
    /// <see cref="StartStreamingAsync"/>, which re-reads them for the channel set about to
    /// stream and then reads the device's verdict on the start; this overload sends no text
    /// command and so can do neither.
    /// <para>
    /// The enabled analog inputs are sent first, because a second client can have changed them, and from
    /// firmware 3.9.0 on also the digital port, the protobuf format and the stream interface. After the
    /// caller selected WiFi over USB, that is the interface that is sent. After it selected the card, the
    /// format and the interface are not sent, because the caller set them up together with the card.
    /// Another client can undo that set-up, and the stream is then not written to the card, with no error.
    /// So such a caller must be the only client from the set-up until the start has gone out. On an
    /// observing connection (<see cref="DaqifiDevice.PreserveActiveStream"/>) these settings of the device
    /// stay as they are.
    /// </para>
    /// <para>
    /// No stop is sent. While another client streams or records, the device refuses these settings.
    /// It also refuses the start during an SD log. A start during a live stream restarts that stream
    /// with the channels of the other client and the rate of this one, so its samples can come to this
    /// connection and are then taken for the enabled channels, and the other client gets no more data.
    /// This overload cannot ask for that. If another program can use the device too, call
    /// <see cref="StartStreamingAsync"/>, which asks first and does not start then.
    /// </para>
    /// <para>
    /// SD logging is switched off first (<c>SYSTem:STORage:SD:ENAble 0</c>). Over USB, firmware
    /// before 3.10.0 would otherwise write the stream over the last recording on the card. Firmware
    /// from 3.10.0 on would refuse the start, over USB while that recording exists and over WiFi
    /// always. To stream to USB and to the card, select
    /// <see cref="StreamInterface.All"/> before this call; then nothing is switched off.
    /// </para>
    /// <para>
    /// The device refuses that while the card is busy. Over WiFi, firmware from 3.10.0 on then
    /// refuses the start too, which only <see cref="StartStreamingAsync"/> reports. Over USB, after a
    /// download that did not complete, and on a connection that
    /// <see cref="DaqifiDevice.InitializeAsync"/> has not set up, it is not known whether it is.
    /// This overload then throws <see cref="SdCardBusyException"/>, and Core
    /// asks the device; <see cref="StartStreamingAsync"/> asks first and then starts.
    /// </para>
    /// </remarks>
    /// <exception cref="SdCardBusyException">
    /// Thrown over USB when it is not known that SD logging is off. Nothing was started.
    /// </exception>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="Daqifi.Core.Communication.Consumers.ConsumerThreadNotExitedException">
    /// Thrown when an earlier SD file download left the device's message reader stopped and it
    /// cannot start again, because its stream is stuck. The start command is not sent, since
    /// nothing would read the stream; reconnect the device (issue #975).
    /// </exception>
    public void StartStreaming() => _session.StartStreaming();

    /// <summary>
    /// Stops streaming data from the device.
    /// </summary>
    /// <remarks>
    /// During an SD card logging session this ends the session completely, the same as
    /// <see cref="StopSdCardLoggingAsync"/>: it asks the same question, and sends the same commands in
    /// the same order, so the card is free and the device is configured for live streaming again.
    /// <para>
    /// A live stream is stopped at once when a frame of it has come in. Before the first frame, the
    /// device can have refused the start because of another client. The device is then asked where its
    /// stream goes, which this waits for: a few hundred milliseconds, or up to 2.5 seconds when the
    /// device gives no answer. Only for the clear answers <see cref="DeviceStreamOwner.OtherClient"/> and
    /// <see cref="DeviceStreamOwner.SdCard"/>, no stop is sent, and <see cref="IsStreaming"/> becomes
    /// <c>false</c>. The stop is sent for <see cref="DeviceStreamOwner.None"/>,
    /// <see cref="DeviceStreamOwner.ThisConnection"/>, <see cref="DeviceStreamOwner.Unknown"/> and
    /// <see cref="DeviceStreamOwner.NotSupported"/>: a stream of this object must not go on. It is sent
    /// without a question while another operation has the device, and after the caller selected a stream
    /// interface.
    /// </para>
    /// <para>
    /// The device has one stream, and it obeys a stop from any connection. When another program has
    /// started the stream again for itself after the first frame of this one, this call ends the stream
    /// of that program. A program that starts with <see cref="StartStreamingAsync"/> does not take a
    /// running stream over. To find out first, call <see cref="GetStreamOwnerAsync"/>.
    /// </para>
    /// </remarks>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="SdCardBusyException">
    /// Thrown when an SD log start, or another stop of the log, is still going out.
    /// </exception>
    public void StopStreaming()
    {
        var session = _session.Current;
        if (session.Kind == StreamingSessionKind.SdCardLog && _sdCardOperations.TryStopSdCardLogging())
        {
            return;
        }

        if (StreamCanBeAnotherClients(session)
            && Task.Run(() => AnotherClientHasTheStreamAsync(CancellationToken.None)).GetAwaiter().GetResult()
            && _session.TryMarkStartRefused(session))
        {
            SafeTrace(() =>
                $"[{nameof(StopStreaming)}] Sent no stop: the device streams or records for another client.");
            return;
        }

        _session.StopStreaming();
    }

    /// <summary>
    /// Whether no frame has shown yet that the device took the start of <paramref name="session"/>, and
    /// the device can be asked.
    /// </summary>
    private bool StreamCanBeAnotherClients(StreamingSession session) =>
        session.Kind == StreamingSessionKind.LiveStream
        && _session.IsRunning(session)
        && _session.LiveStreamGoesToThisLink
        && Transport != null
        && IsConnected
        && !SendsAreHeldBack
        && _frameDecoder.AdmittedStreamFrameCount == 0;

    /// <summary>
    /// Asks the device, ahead of a stop, whether the stream it runs is another client's. Only that
    /// answer holds a stop back.
    /// </summary>
    /// <remarks>
    /// A caller that cannot await runs this on the thread pool, so that its synchronization context is
    /// not needed for the answer. The execution context goes with it, so that a caller that has the
    /// device already can ask too.
    /// </remarks>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <exception cref="OperationCanceledException">The caller cancelled.</exception>
    private async Task<bool> AnotherClientHasTheStreamAsync(CancellationToken cancellationToken) =>
        // During a log of this object, a log on the card is ThisConnection, so its own stop goes out.
        (await AskAheadOfStopAsync(cancellationToken).ConfigureAwait(false)).Owner
            is DeviceStreamOwner.OtherClient or DeviceStreamOwner.SdCard;

    /// <summary>Asks as <see cref="AnotherClientHasTheStreamAsync"/> does, and gives all of the answer.</summary>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <exception cref="OperationCanceledException">The caller cancelled.</exception>
    private async Task<StreamAnswer> AskAheadOfStopAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var limit = new CancellationTokenSource(StopOwnerQuestionLimit, Clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
            var answer = StreamAnswer.None;
            await RunExclusiveAsync(
                async ct => answer = await AskStreamOwnerCoreAsync(ct).ConfigureAwait(false),
                linked.Token).ConfigureAwait(false);

            return answer;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // A stream of this object must always be stopped, so no answer does not hold the stop back.
            SafeTrace(() => $"[{nameof(StopStreaming)}] Could not ask whose stream the device runs: {ex.Message}");
            return StreamAnswer.None;
        }
    }

    /// <summary>How long a stop waits for the device to say whose stream it runs.</summary>
    internal virtual TimeSpan StopOwnerQuestionLimit => TimeSpan.FromSeconds(2.5);

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// The device is asked first whose stream it runs. When another client streams or records, this
    /// throws <see cref="DeviceInUseByOtherClientException"/> and changes nothing; when the device gives
    /// no answer, <see cref="DeviceCommandFailedException"/>, and the call can be repeated. A stream that
    /// was left behind on this connection is stopped, but its frames can hide the answer: then call
    /// <see cref="StopStreamingAsync"/>, or connect again, and start again. Another client can still start in the short time
    /// between the answer and the start. The start then takes that stream over.
    /// </para>
    /// <para>
    /// Then three steps, and the first two are what keep the third from ever firing. The capability
    /// document is re-read so <see cref="CurrentMaximumSampleRateHz"/> describes the channel
    /// set about to stream rather than the one enabled at the last read;
    /// <see cref="StartStreaming"/> then lowers the rate to it. Only after that is the device
    /// asked anything, so a start the firmware refused for any other reason reaches the caller
    /// as a <see cref="DeviceCommandFailedException"/> instead of being left on the device for
    /// the next connect to trip over (issues #899 and #898).
    /// </para>
    /// <para>
    /// Asking is a text exchange, which stops the reader decoding protobuf frames for its
    /// duration, so it runs only once the device has had its chance to send a frame and has sent
    /// none. A stream that is delivering data is never interrupted by it. When the device refused
    /// the start, its error code is in the exception, and the message says so when the device streams
    /// all the same, which it then does for another client; when it accepted it but reports that it is
    /// not streaming, <see cref="DeviceCommandFailedException.ErrorCode"/> is <c>null</c>.
    /// </para>
    /// <para>
    /// A stream another caller stops while this is waiting is left stopped, and this ends as
    /// cancelled: the device never confirmed it, and nothing failed. The same goes for one that is
    /// stopped and started again: the new stream is the other caller's, and is left alone.
    /// </para>
    /// </remarks>
    /// <exception cref="Daqifi.Core.Communication.Consumers.ConsumerThreadNotExitedException">
    /// Thrown when the device's message reader is stopped and cannot start again; see
    /// <see cref="StartStreaming"/>.
    /// </exception>
    /// <exception cref="SdCardBusyException">
    /// Thrown over USB when the device would not switch SD logging off within five seconds, because
    /// its card is busy. Nothing was started.
    /// </exception>
    /// <exception cref="DeviceInUseByOtherClientException">
    /// Thrown when another client streams or records on the device. Nothing was changed.
    /// </exception>
    public async Task StartStreamingAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!IsStreaming)
        {
            // Ahead of everything that changes the device.
            await EnsureStartTakesNoStreamOverAsync(cancellationToken).ConfigureAwait(false);
            await SwitchSdLoggingOffBeforeStartAsync(cancellationToken).ConfigureAwait(false);
        }

        await RefreshSampleRateCapAsync(cancellationToken).ConfigureAwait(false);

        // Evidence that the device is streaming has to be newer than this call. A new session
        // counts its frames from zero, so what must not be there is a frame of the stream before
        // it; a running one has frames already, and those say only that it was streaming once.
        var stopWaitedFor = _session.LastStopSent;
        if (!IsStreaming
            && _session.RemainingSettleTime(StoppedStreamSettleDelay) is var settle
            && settle > TimeSpan.Zero)
        {
            await Task.Delay(settle, Clock, cancellationToken).ConfigureAwait(false);
        }

        var (session, startSent) = _session.StartStreaming();
        var framesBefore = startSent || _session.IsStartHeldBack(session) ? 0L : _frameDecoder.AdmittedStreamFrameCount;

        Exception? confirmationFailure = null;
        try
        {
            await ConfirmStreamStartedAsync(session, startSent, stopWaitedFor, framesBefore, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            confirmationFailure = ex;
        }

        // A start parked behind an operation on another flow is dropped, not sent, when the backlog
        // overflows, or when that operation was a raw capture that cannot restart the reader. The wait then sees the session end, or the exchange
        // that follows it fails on the same stuck reader; neither is a refusal, so the reason the
        // start never reached the device goes out in place of either (issue #975).
        if (session.StartNotSent is { } notSent)
        {
            if (notSent is not (ConsumerThreadNotExitedException or DeviceNotConnectedException or SdCardBusyException))
            {
                throw DeviceCommandFailedException.NotSent(
                    ScpiMessageProducer.StartStreaming(SampleRateHz).Data.Trim(), notSent);
            }

            ExceptionDispatchInfo.Capture(notSent).Throw();
        }

        if (confirmationFailure != null)
        {
            ExceptionDispatchInfo.Capture(confirmationFailure).Throw();
        }
    }

    /// <summary>
    /// Asks the device whose stream it runs, ahead of a live start.
    /// </summary>
    /// <remarks>
    /// The device takes a start during a stream. It then runs that stream again with the channels it
    /// had, and from USB it can move to WiFi: the other client gets no more data, and this one takes
    /// the values for those of its own channels. A stream that already comes to this connection has no
    /// other receiver, so it was left behind here, and is stopped. The answer to that stop comes after
    /// its last frame, so none of them gets into the new session.
    /// </remarks>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <exception cref="DeviceInUseByOtherClientException">Another client streams or records. Nothing was changed.</exception>
    /// <exception cref="DeviceCommandFailedException">
    /// The device did not say whose stream it runs, or its firmware is too old for that. Nothing was changed.
    /// </exception>
    internal async Task EnsureStartTakesNoStreamOverAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        var owner = await AskStreamOwnerAsync(cancellationToken).ConfigureAwait(false);
        if (owner is DeviceStreamOwner.Unknown or DeviceStreamOwner.NotSupported)
        {
            throw DeviceCommandFailedException.StreamOwnerUnknown(ScpiMessageProducer.StartStreaming(SampleRateHz).Data.Trim());
        }

        // Only these two are free. A value that is added later is not, until it is handled here.
        if (owner is not (DeviceStreamOwner.None or DeviceStreamOwner.ThisConnection))
        {
            throw new DeviceInUseByOtherClientException(ScpiMessageProducer.StartStreaming(SampleRateHz).Data.Trim());
        }

        if (owner == DeviceStreamOwner.ThisConnection && !IsStreaming && !PreserveActiveStream)
        {
            await StopStreamingAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Re-reads the capability document so the sample-rate cap describes the channel set that
    /// is about to stream.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The device computes <see cref="CapabilityStreaming.CurrentMaximumSampleRateHz"/> for the set
    /// enabled at the moment of the read, so the figure goes stale the moment a caller enables
    /// or disables a channel — which is exactly what a caller does just before starting a
    /// stream. Without this the cap applied at the start could be the one from connect time.
    /// </para>
    /// <para>
    /// Best-effort, and silent when it cannot be done: a device whose firmware predates the
    /// document (v3.5.0) does not even send the query, and a read that fails leaves the
    /// previously-known figures in place, which is a worse cap than a fresh one but a far
    /// better one than none. The start itself still runs, and still applies whatever cap is
    /// known. Skipped entirely while a stream is running, both because the start is then a
    /// no-op and because the read is a text exchange that would interrupt the live stream.
    /// </para>
    /// <para>
    /// <b>Why only when it can change the start.</b> A text exchange on the bench NQ1 costs about a
    /// second, which is far too much to add to every start. The cap falls as analog inputs are
    /// enabled, so when every input now enabled was enabled at the read, the true cap is no lower
    /// than the known one, and a rate below the known one needs no read. A rate above it does, once
    /// an input was switched off: the known cap would lower it for nothing (issue #1402). An input that was <i>not</i> enabled then is
    /// where the known figure can be too high, which is exactly the case that produces a dead
    /// stream, and that is when the read is paid for. The number of inputs does not tell: one that
    /// shares a converter lowers the cap more than one with a converter of its own. A stream that
    /// goes to the SD card too has a lower cap as well. In practice the read is paid for on the
    /// first start after channels are enabled, and not on the ones after it.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">A cancellation token to observe while reading.</param>
    private async Task RefreshSampleRateCapAsync(CancellationToken cancellationToken)
    {
        if (IsStreaming || Transport == null)
        {
            return;
        }

        if (_lastCapabilityRead is { } lastRead
            && ReferenceEquals(lastRead.Document, Metadata.CapabilityDocument))
        {
            var analogInputs = EnabledAnalogInputs();
            var toSdCard = _session.CardSelectedForLiveStream;
            var capIsExact = analogInputs.SetEquals(lastRead.AnalogInputs) && toSdCard == lastRead.StreamsToSdCard;
            var capCannotBeTooHigh = analogInputs.IsSubsetOf(lastRead.AnalogInputs) && (lastRead.StreamsToSdCard || !toSdCard);

            // 0 is the cap with no analog input on, which lowers no rate.
            var capHz = CurrentMaximumSampleRateHz;
            var capWouldLowerTheRate = capHz > 0 && SampleRateHz > capHz;
            if (capIsExact || (capCannotBeTooHigh && !capWouldLowerTheRate))
            {
                return;
            }
        }

        try
        {
            // The device computes the cap for whatever set is enabled at the moment it answers,
            // which is unknowable if the set changed while the read was out, in either direction.
            // Such a read vouches for nothing, and since this start is about to rely on the cap
            // it is asked again for the set as it is now — a few times, then the start goes ahead
            // on the last answer rather than never starting while a caller keeps reconfiguring.
            for (var read = 1; read <= MaxCapabilityReadsPerStart; read++)
            {
                var channelStateBefore = ChannelStateVersion;
                var analogInputsQueried = EnabledAnalogInputs();
                var toSdCardQueried = _session.CardSelectedForLiveStream;
                var document = await ReadCapabilityDocumentAsync(cancellationToken).ConfigureAwait(false);
                if (ChannelStateVersion != channelStateBefore || _session.CardSelectedForLiveStream != toSdCardQueried)
                {
                    continue;
                }

                // Recorded when the read produced the cap now in force: a fresh document, or no
                // document on a device that has none at all, which asking again with the same set
                // would only fail to produce again. Not recorded when the read returned nothing
                // but an older document is still in the metadata (a malformed or incomplete
                // reply), since that cap describes an earlier channel set and must not be vouched
                // for under this one. Not recorded when the read threw either; both are retried
                // on the next start.
                if (document is not null || Metadata.CapabilityDocument is null)
                {
                    _lastCapabilityRead = new CapabilityRead(document, analogInputsQueried, toSdCardQueried);
                }

                break;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            SafeTrace(() =>
                $"[{nameof(StartStreamingAsync)}] Could not re-read the capability document; "
                + $"the sample-rate cap may describe an earlier channel set: {ex.Message}");
        }
    }

    /// <summary>
    /// Waits for the device to prove it is streaming, and asks it when it does not.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The start command is fire-and-forget, so a refusal used to be invisible: the device
    /// answered SCPI <c>-222</c>, Core reported <see cref="IsStreaming"/> as <c>true</c>, and
    /// not one sample ever arrived (issue #899). The refusal then sat in the queue and broke the
    /// next connect (issue #898).
    /// </para>
    /// <para>
    /// The queue read cannot simply follow the start command, because it is a text exchange and
    /// a text exchange switches the device's reader from decoding protobuf to framing reply
    /// lines — on a healthy stream that would throw away the samples the caller asked for, and
    /// the binary frames arriving meanwhile would be read as reply lines. So the arrival of a
    /// single frame is taken as proof and ends the wait, and only a device that sent nothing at
    /// all is questioned. A refused start sends nothing, so it is always questioned.
    /// </para>
    /// <para>
    /// This ordering survived the removal of the consumer swap (issue #900) on purpose. One
    /// reader now serves both kinds of traffic, but it frames one kind at a time: the exchange
    /// tells it which, rather than letting it guess from the bytes, because a wrong guess on this
    /// wire destroys data (#268). So the reader still cannot decode a stream frame and a reply
    /// line in the same instant, and an error-queue read on a delivering stream would still cost
    /// that stream its frames for the exchange's duration.
    /// </para>
    /// <para>
    /// The budget scales with the rate, because "nothing yet" only means something after a
    /// sample period or two, and a quick restart can have its first two frames discarded as
    /// possible leftovers (<see cref="StreamFrameGate.LeftoverWindowSamplePeriods"/>): four periods,
    /// held between <see cref="MinStartConfirmationMs"/> and <see cref="MaxStartConfirmationMs"/>. A
    /// delivering stream returns from here as soon as its first frame lands, which at any rate
    /// above a few hertz is a handful of milliseconds.
    /// </para>
    /// <para>
    /// Two questions, in this order. The error queue first, because it says why: only a reply
    /// that parses as a non-zero SCPI error counts as a refusal. A clean queue, or one that could
    /// not be read, says nothing either way, so then the device is asked outright whether it is
    /// streaming. A slow stream answers yes here long before its first frame; a device with no
    /// analog channels enabled, which does not always start and does not always say why, answers
    /// no.
    /// </para>
    /// <para>
    /// A first frame later than the budget starts a stream that hides the answers. So after a queue
    /// without an error, and after a question without an answer, a frame counts as proof again.
    /// </para>
    /// </remarks>
    /// <param name="session">
    /// The session being confirmed. Evidence counts, and a refusal ends a session, only while this
    /// is still the current one.
    /// </param>
    /// <param name="startSent">
    /// Whether this call sent the start. When it did not, the error queue is not this call's to
    /// judge: whatever it holds came from something else.
    /// </param>
    /// <param name="stopWaitedFor">The last stop before this call's start, whose frames it has waited for.</param>
    /// <param name="framesBefore">How many frames of the session predate the call and so prove nothing.</param>
    /// <param name="cancellationToken">A cancellation token to observe while waiting.</param>
    /// <exception cref="DeviceCommandFailedException">
    /// Thrown when the device refused the start, reports that it is not streaming, or did not answer.
    /// </exception>
    private async Task ConfirmStreamStartedAsync(
        StreamingSession session,
        bool startSent,
        object? stopWaitedFor,
        long framesBefore,
        CancellationToken cancellationToken)
    {
        if (await WaitForStreamFrameAsync(
                session, startSent, stopWaitedFor, framesBefore, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var command = ScpiMessageProducer.StartStreaming(SampleRateHz).Data.Trim();

        var (refusal, isOfTheStart) = startSent
            ? await ReadStartRefusalAsync(cancellationToken).ConfigureAwait(false)
            : (null, false);

        if (refusal != null && isOfTheStart)
        {
            await ThrowIfAnotherClientStreamsAsync(refusal).ConfigureAwait(false);
            ThrowRefused(refusal);
        }

        // The first frame can come late, while the queue is read. The frames after it then hide the
        // answer to each question, so look for one again before the next question.
        if (startSent
            && refusal == null
            && await WaitForStreamFrameAsync(
                session, startSent, stopWaitedFor, framesBefore, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var (isStreaming, reply) = await QueryStreamingStateAsync(
            StartedStateResponseTimeout, cancellationToken).ConfigureAwait(false);

        // Stopped from another thread while the device was being asked: its "no" is that stop, not
        // a refused start.
        ThrowIfSessionEnded(session);

        if (isStreaming == true)
        {
            return;
        }

        if (isStreaming == null)
        {
            // The same for a first frame that came during this question.
            if (startSent
                && refusal == null
                && await WaitForStreamFrameAsync(
                    session, startSent, stopWaitedFor, framesBefore, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            throw DeviceCommandFailedException.Unconfirmed(command, reply);
        }

        if (refusal != null)
        {
            ThrowRefused(refusal);
        }

        // An SD log the device has ended by itself still owns the card's bus on this side;
        // StopSdCardLoggingAsync is what hands that back.
        if (session.Kind != StreamingSessionKind.SdCardLog)
        {
            MarkStartRefusedOrThrowIfSessionEnded(session);
        }

        throw DeviceCommandFailedException.Contradicted(
            command, "reports that it is not streaming", reply!);

        // The device refuses a busy one's settings with these codes too, and says nothing about the
        // cause. A device that streams although it refused this start does so for somebody else.
        async Task ThrowIfAnotherClientStreamsAsync(string error)
        {
            if (!ScpiResponseClassifier.TryParseSystemErrorReplyCode(error, out var code)
                || code is not (ExecutionErrorCode or SettingsConflictErrorCode))
            {
                return;
            }

            try
            {
                (var streams, _) = await QueryStreamingStateAsync(
                    StartedStateResponseTimeout, cancellationToken).ConfigureAwait(false);
                if (streams != true)
                {
                    return;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                SafeTrace(() =>
                    $"[{nameof(StartStreamingAsync)}] The start was refused and the device could not be asked why: {ex.Message}");
                return;
            }

            MarkStartRefusedOrThrowIfSessionEnded(session);
            throw new DeviceInUseByOtherClientException(command, code, error);
        }

        [DoesNotReturn]
        void ThrowRefused(string error)
        {
            // The device is not streaming, whatever the flag says, so put the session back before
            // the exception leaves: a device reported as streaming while it sits idle also makes
            // the next StartStreaming() a silent no-op.
            MarkStartRefusedOrThrowIfSessionEnded(session);

            throw ScpiResponseClassifier.TryParseSystemErrorReplyCode(error, out var code) && code != 0
                ? new DeviceCommandFailedException(command, code, error)
                : new DeviceCommandFailedException(command, error);
        }
    }

    /// <summary>
    /// Throws when the session being confirmed is no longer the current one.
    /// </summary>
    /// <exception cref="DeviceNotConnectedException">The connection ended, and the session with it.</exception>
    /// <exception cref="OperationCanceledException">Another caller stopped the stream, or stopped and restarted it.</exception>
    private void ThrowIfSessionEnded(StreamingSession session)
    {
        if (!ReferenceEquals(_session.Current, session))
        {
            ThrowSessionEnded();
        }
    }

    /// <summary>
    /// Ends <paramref name="session"/> because the device is not streaming it, or throws as
    /// <see cref="ThrowIfSessionEnded"/> does when it is no longer the one to end.
    /// </summary>
    private void MarkStartRefusedOrThrowIfSessionEnded(StreamingSession session)
    {
        if (!_session.TryMarkStartRefused(session))
        {
            ThrowSessionEnded();
        }
    }

    private void ThrowSessionEnded()
    {
        EnsureConnected();

        throw new OperationCanceledException(
            "The stream was stopped before the device had confirmed that it started.");
    }

    /// <summary>
    /// Reads the device's error queue for a refusal of the start that has just been sent.
    /// </summary>
    /// <remarks>
    /// Over WiFi, SD logging is switched off ahead of the start without waiting for the answer. A
    /// card that is busy for a moment refuses that with the same code a start can be refused with,
    /// and the start can still be taken. When both are refused there are two errors; when there is
    /// one, only the device can say whether it was the start's.
    /// </remarks>
    /// <returns>
    /// The refusal, or <c>null</c> when the queue holds none or could not be read; and whether it is
    /// certain to be the start's.
    /// </returns>
    private async Task<(string? Refusal, bool IsOfTheStart)> ReadStartRefusalAsync(CancellationToken cancellationToken)
    {
        try
        {
            var errors = await DrainErrorQueueAsync(StartConfirmationErrorQueueReads, cancellationToken)
                .ConfigureAwait(false);
            var canBeTheSwitchOffs = !IsUsbConnection
                && errors.Count == 1
                && ScpiResponseClassifier.TryParseSystemErrorReplyCode(errors[0], out var code)
                && code == ExecutionErrorCode;

            return (LastScpiErrorReply(errors), !canBeTheSwitchOffs);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Says nothing about the start, and the device is about to be asked directly. If the
            // link is the problem, that question reports it.
            SafeTrace(() =>
                $"[{nameof(StartStreamingAsync)}] The device sent no stream frame and its error "
                + $"queue could not be read: {ex.Message}");
            return (null, false);
        }
    }

    /// <summary>
    /// Asks the device whether it is streaming (<c>SYSTem:StreamData?</c>).
    /// </summary>
    /// <remarks>
    /// Stream frames that are still arriving are taken out of the reply, and they do not count as the start of
    /// one: over WiFi, the frames of a stopped stream can come in well ahead of it. Asked again when no answer
    /// could be read, because a cut frame can still make a reply unreadable, and a lost reply is worth one more
    /// question.
    /// </remarks>
    /// <param name="responseTimeout">How long to wait for the first line of each answer.</param>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <returns>
    /// The device's answer and the line it was in; <c>null</c> and the last SCPI error the device
    /// reported, if any, when it gave none.
    /// </returns>
    internal async Task<(bool? IsStreaming, string? Reply)> QueryStreamingStateAsync(
        TimeSpan responseTimeout,
        CancellationToken cancellationToken)
    {
        string? error = null;

        using var scope = EndExchangesOn(FinalReply.NoneAmongFrames);
        for (var attempt = 1; attempt <= StreamingStateQueryAttempts; attempt++)
        {
            var lines = await ExecuteTextCommandAsync(
                () => Send(ScpiMessageProducer.GetStreamingState),
                responseTimeout: responseTimeout,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            // The last one, because a reply to an earlier question can only precede this one's.
            for (var i = lines.Count - 1; i >= 0; i--)
            {
                // The firmware answers exactly 1 or 0 (SCPI_IsStreaming).
                switch (lines[i].Trim())
                {
                    case "1":
                        return (true, "1");
                    case "0":
                        return (false, "0");
                }
            }

            error = ScpiResponseClassifier.GetLastScpiErrorLine(lines) ?? error;
        }

        return (null, error);
    }

    /// <summary>
    /// How long one question of <see cref="GetStreamOwnerAsync"/> can take, on top of
    /// <see cref="RemainingStopTime"/>.
    /// </summary>
    internal virtual TimeSpan StreamOwnerQuestionLimit => TimeSpan.FromSeconds(4);

    /// <summary>How long the device has for the first line of its answer to one.</summary>
    internal virtual TimeSpan StreamOwnerResponseTimeout => TimeSpan.FromSeconds(1);

    /// <summary>For how long a new connection starts the question again when it got no complete answer.</summary>
    private static readonly TimeSpan StreamOwnerAskAgainLimit = TimeSpan.FromSeconds(2.5);

    /// <summary>
    /// How much longer the last stop of this object can keep the device from answering; zero when none
    /// can. It closes a log first, which takes seconds.
    /// </summary>
    private TimeSpan RemainingStopTime => _session.RemainingSettleTime(StoppedStateResponseTimeout);

    /// <summary>
    /// Asks the device whether it streams, and finds out whether that is a stream of this connection
    /// or of another program. Changes nothing on the device.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only the answer of the device counts. <see cref="IsStreaming"/> and frames that come in are no
    /// proof, because another program can have started the stream again for itself since. Frames that
    /// come in during the question are lost, and they can hide the answer: the result is then
    /// <see cref="DeviceStreamOwner.Unknown"/>. In the moment after the answer another program can
    /// still start a stream.
    /// </para>
    /// <para>
    /// The device says which link its stream goes to, not which program started it. It takes one WiFi
    /// client. On macOS and Linux two programs can have the same serial port open when one of them did
    /// not ask for it alone; they are the same connection for the device.
    /// </para>
    /// <para>
    /// On a connection that <see cref="DaqifiDevice.InitializeAsync"/> has not initialized, this can be
    /// asked too (<see cref="DeviceConnectionOptions.InitializeDevice"/> off). Then
    /// <see cref="DaqifiDevice.InitializeAsync"/> takes the device over, and a disconnect leaves it as it
    /// is. There, the frames of a stream to this link do not hide the answer. The answer also says which
    /// board it is: after any result but <see cref="DeviceStreamOwner.Unknown"/>,
    /// <see cref="DeviceMetadata.SerialNumber"/> in <see cref="DaqifiDevice.Metadata"/> is the one of this
    /// board. Firmware before 3.5.0 does not say its serial number here.
    /// </para>
    /// <para>
    /// The operations on the SD card ask this before their stream stop. They are refused with
    /// <see cref="SdCardInUseByOtherClientException"/> for <see cref="DeviceStreamOwner.OtherClient"/>
    /// and <see cref="DeviceStreamOwner.SdCard"/>, and with <see cref="SdCardOperationException"/> for
    /// <see cref="DeviceStreamOwner.Unknown"/> and <see cref="DeviceStreamOwner.NotSupported"/>.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <returns>Whose stream the device runs.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    public async Task<DeviceStreamOwner> GetStreamOwnerAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureConnected();
        return await AskStreamOwnerAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks the device whether it is in standby. If it is, switches it on and waits until it says that it
    /// is on.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The button of a board puts it in standby, and over USB it stays connected. It then refuses a start
    /// until about 1 s after it was switched on. A connect switches it on too, so this is for a board
    /// that is connected already. Call it before a start.
    /// </para>
    /// <para>
    /// Nothing else changes on the device. During a stream or a log of this object nothing is asked,
    /// because the device is on then. The questions take a moment, and the whole call at most about 8 s.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <returns>What the device said, and whether it was switched on.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    public async Task<DeviceWakeResult> WakeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureConnected();
        return await _wake.WakeAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <see cref="GetStreamOwnerAsync"/> without its checks. A seam: a subclass that answers text
    /// exchanges from a script answers this one here.
    /// </summary>
    internal virtual async Task<DeviceStreamOwner> AskStreamOwnerAsync(CancellationToken cancellationToken)
    {
        var owner = DeviceStreamOwner.Unknown;
        var session = _session.Current;
        await RunExclusiveAsync(
            async ct =>
            {
                using var limit = new CancellationTokenSource(StreamOwnerQuestionLimit + RemainingStopTime, Clock);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
                try
                {
                    owner = (await AskStreamOwnerCoreAsync(linked.Token).ConfigureAwait(false)).Owner;
                }
                catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    // Data that comes to this connection without a pause kept the exchange open.
                }
            },
            cancellationToken).ConfigureAwait(false);

        // A start of this object that came during the question was held back, and went out behind it.
        return owner == DeviceStreamOwner.None
            && _session.Current is { Kind: StreamingSessionKind.LiveStream } started
            && !ReferenceEquals(started, session)
                ? DeviceStreamOwner.ThisConnection
                : owner;
    }

    /// <summary>What the device said about its stream.</summary>
    /// <param name="Owner">Whose stream it is.</param>
    /// <param name="Destination">Where it goes, or <c>null</c> when the device did not say.</param>
    private readonly record struct StreamAnswer(DeviceStreamOwner Owner, StreamInterface? Destination)
    {
        /// <summary>The device gave no clear answer.</summary>
        internal static StreamAnswer None => new(DeviceStreamOwner.Unknown, null);
    }

    private async Task<StreamAnswer> AskStreamOwnerCoreAsync(CancellationToken cancellationToken)
    {
        if (State != DeviceState.Ready)
        {
            return new(await AskStreamOwnerOnNewConnectionAsync(cancellationToken).ConfigureAwait(false), null);
        }

        // Both answers are bare numbers, and a 1 is "it streams" as well as "to WiFi". So no earlier
        // answer may still be on its way, and each question goes out one time: a second try could get
        // the answer to the first, and the next question the answer to the second.
        var stopping = RemainingStopTime;
        var firstReplyTimeout = stopping > StreamOwnerResponseTimeout ? stopping : StreamOwnerResponseTimeout;
        if (!await WaitForEarlierRepliesAsync(firstReplyTimeout, StreamOwnerResponseTimeout, cancellationToken)
            .ConfigureAwait(false))
        {
            return StreamAnswer.None;
        }

        var isStreaming = await AskNumberOnceAsync(ScpiMessageProducer.GetStreamingState, cancellationToken)
            .ConfigureAwait(false);
        if (isStreaming != 1)
        {
            return isStreaming == 0 ? new(DeviceStreamOwner.None, null) : StreamAnswer.None;
        }

        // While it streams, the device answers with the interface the stream goes to, also when the
        // start left the choice to the device.
        var destination = (StreamInterface?)await AskNumberOnceAsync(
            ScpiMessageProducer.GetStreamInterface, cancellationToken).ConfigureAwait(false);

        return new(OwnerOfStreamTo(destination), destination);
    }

    /// <summary>
    /// The question on a connection that is not initialized. The frames of a stream that was left on can
    /// come to it, so all of the answer is one line that no frame can look like. Whole frames inside it
    /// are taken out. When that line is not complete, or none came, this asks again. An answer to an earlier question does not count.
    /// </summary>
    private async Task<DeviceStreamOwner> AskStreamOwnerOnNewConnectionAsync(CancellationToken cancellationToken)
    {
        var startedAt = Clock.GetTimestamp();
        var connection = StatusConnectionStamp;
        do
        {
            if (!await WaitForEarlierStreamStateAsync(StreamOwnerResponseTimeout, cancellationToken).ConfigureAwait(false))
            {
                break;
            }

            // The device repeats the question until a connect has switched that off, so the time for
            // the answer starts again behind that line.
            using var scope = EndExchangesOn(FinalReply.StreamState);
            var lines = await ExecuteTextCommandAsync(
                () => Send(ScpiMessageProducer.GetStreamState),
                responseTimeout: StreamOwnerResponseTimeout,
                completionTimeout: StreamOwnerResponseTimeout,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            foreach (var line in lines)
            {
                if (IdentificationReply.TryReadStreamState(line) is not { } state)
                {
                    continue;
                }

                NoteEarlierRepliesAreIn();
                NoteSerialNumberIn(line, connection);
                return state switch
                {
                    { IsStreaming: false } => DeviceStreamOwner.None,
                    { Interface: null } => DeviceStreamOwner.NotSupported,
                    // With SD logging on, a stream to USB goes to the card too, and firmware before
                    // 3.5.0 does not say whether it is on.
                    { Interface: StreamInterface.Usb, SdLoggingIsOn: true } => DeviceStreamOwner.SdCard,
                    { Interface: StreamInterface.Usb, SdLoggingIsOn: null } when IsUsbConnection => DeviceStreamOwner.NotSupported,
                    _ => OwnerOfStreamTo(state.Interface),
                };
            }
        }
        while (Clock.GetElapsedTime(startedAt) < StreamOwnerAskAgainLimit);

        return DeviceStreamOwner.Unknown;
    }

    /// <summary>The answer also says which board it is, so a program can know that before it takes the board over.</summary>
    private void NoteSerialNumberIn(string answer, int connection)
    {
        if (IdentificationReply.TryRead(answer)?.DeviceSn is not { } reported || reported == 0)
        {
            return;
        }

        var serialNumber = reported.ToString(CultureInfo.InvariantCulture);
        OnSerialNumberReported(serialNumber, connection);
        UpdateMetadata(metadata => metadata with { SerialNumber = serialNumber });
    }

    private DeviceStreamOwner OwnerOfStreamTo(StreamInterface? destination)
    {
        // Data that goes to this link has no other receiver. A recording is this object's when it
        // started one. Everything else is not this connection's to stop.
        return destination switch
        {
            null or > StreamInterface.All => DeviceStreamOwner.Unknown,
            StreamInterface.Usb when IsUsbConnection => DeviceStreamOwner.ThisConnection,
            StreamInterface.Wifi when !IsUsbConnection => DeviceStreamOwner.ThisConnection,
            StreamInterface.SdCard when IsLoggingToSdCard => DeviceStreamOwner.ThisConnection,
            // The firmware's 3 is USB and the card at the same time.
            StreamInterface.SdCard or StreamInterface.All => DeviceStreamOwner.SdCard,
            _ => DeviceStreamOwner.OtherClient,
        };
    }

    /// <summary>
    /// Asks a question whose answer is a number, one time. <c>null</c> when the answer did not come in
    /// time, or when more than one number came.
    /// </summary>
    /// <remarks>
    /// Nothing in a bare number says that it is the last line, so <c>*IDN?</c> goes out behind the question.
    /// The device answers in order, so its reply ends the exchange, and a start does not wait out the quiet
    /// window. When it does not come, the exchange ends as any other.
    /// While an earlier reply to <c>*IDN?</c> is missing, the next one would not end anything. So it does not
    /// go out, and one start adds at most one lost reply to those that
    /// <see cref="DaqifiDevice.WaitForEarlierRepliesAsync"/> has to wait for. The missing one can come ahead of
    /// the number, which still has its full time then.
    /// </remarks>
    private async Task<int?> AskNumberOnceAsync(IOutboundMessage<string> question, CancellationToken cancellationToken)
    {
        var asksForIdentification = !OwesIdentification;
        using var scope = EndExchangesOn(
            asksForIdentification ? FinalReply.IdentificationBehindAnswer : FinalReply.NoneButIdentificationIsLate);
        var lines = await ExecuteTextCommandAsync(
            () =>
            {
                Send(question);
                if (asksForIdentification)
                {
                    Send(ScpiMessageProducer.GetDeviceIdentity);
                }
            },
            responseTimeout: StreamOwnerResponseTimeout,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        int? answer = null;
        var isIdentificationIn = false;
        foreach (var line in lines)
        {
            // One ahead of the answer is late, and then the one behind it can still come in.
            isIdentificationIn |= answer != null && IdentificationReply.IsIn(line);
            if (!int.TryParse(line.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                continue;
            }

            if (answer != null)
            {
                return null;
            }

            answer = number;
        }

        if (isIdentificationIn || (answer != null && !asksForIdentification))
        {
            NoteEarlierRepliesAreIn();
        }

        return answer;
    }

    /// <summary>
    /// Waits until the device has sent a stream frame beyond the first
    /// <paramref name="framesBefore"/> of the session, or the confirmation budget for the current
    /// rate runs out.
    /// </summary>
    /// <param name="session">The session whose frame is waited for.</param>
    /// <param name="startSent">Whether the caller sent its start.</param>
    /// <param name="stopWaitedFor">The stop whose frames the caller has waited for before that.</param>
    /// <param name="framesBefore">How many of the session's frames do not count.</param>
    /// <param name="cancellationToken">A cancellation token to observe while waiting.</param>
    /// <returns><c>true</c> when a frame arrived; <c>false</c> when the budget ran out first.</returns>
    private async Task<bool> WaitForStreamFrameAsync(
        StreamingSession session,
        bool startSent,
        object? stopWaitedFor,
        long framesBefore,
        CancellationToken cancellationToken)
    {
        var budgetMs = Math.Clamp(
            4000.0 / Math.Max(1, SampleRateHz),
            MinStartConfirmationMs,
            MaxStartConfirmationMs);

        var startedAt = Clock.GetTimestamp();

        while (true)
        {
            // Read before the count, which starts again when a held-back start goes out: until then
            // the frames arriving are those of the stream before it. So can those be that arrive
            // right after a stop. This call has waited for them before its own start, but a stop
            // that was held back can go out right ahead of that.
            var proveNothing = _session.IsStartHeldBack(session)
                || ((!startSent || !ReferenceEquals(_session.LastStopSent, stopWaitedFor))
                    && _session.RemainingSettleTime(StoppedStreamSettleDelay) > TimeSpan.Zero);
            var admitted = _frameDecoder.AdmittedStreamFrameCount;

            // Checked after the count is read, so a frame of a later session cannot be taken for
            // one of this. A stream stopped from another thread while this waited is not a refused
            // start, so there is nothing to ask the device about either.
            ThrowIfSessionEnded(session);

            if (proveNothing)
            {
                framesBefore = admitted;
            }
            else if (admitted > framesBefore)
            {
                return true;
            }
            else
            {
                // The count starts again when a held-back start goes out.
                framesBefore = Math.Min(framesBefore, admitted);
            }

            if (Clock.GetElapsedTime(startedAt).TotalMilliseconds >= budgetMs)
            {
                return false;
            }

            await Task.Delay(StartConfirmationPollInterval, Clock, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The last line in <paramref name="lines"/> that is a <c>SYSTem:ERRor?</c> reply reporting
    /// a real error, or <c>null</c> when none is.
    /// </summary>
    /// <remarks>
    /// Every line is classified rather than the first one taken, because a drained queue can
    /// hand back more than one entry and because an unreadable line must never be reported as a
    /// refusal. The last is chosen for the same reason
    /// <see cref="ScpiResponseClassifier.GetLastScpiErrorLine"/> does: the most recent entry is
    /// the one closest to the command that was just sent.
    /// </remarks>
    private static string? LastScpiErrorReply(IReadOnlyList<string> lines)
    {
        string? last = null;

        foreach (var line in lines)
        {
            if (ScpiResponseClassifier.IsSystemErrorReplyLine(line)
                && ScpiResponseClassifier.TryParseSystemErrorReplyCode(line, out var code)
                && code != 0)
            {
                last = line;
            }
        }

        return last;
    }

    /// <summary>
    /// The numbers of the analog <i>input</i> channels enabled right now, with an enable that is held
    /// back, which a start goes out behind — what the device's sample-rate cap moves with.
    /// </summary>
    /// <remarks>
    /// Analog outputs are not streamed and digital pins are captured on the analog sample tick
    /// rather than driving one of their own, which is why neither counts here; see
    /// <see cref="SampleRateCap"/>.
    /// </remarks>
    private HashSet<int> EnabledAnalogInputs() => GetChannelsSnapshot()
        .Where(channel => channel.Type == ChannelType.Analog && _channelControl.IsEnabledAheadOfNextSend(channel))
        .Select(channel => channel.ChannelNumber)
        .ToHashSet();

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Sends what <see cref="StopStreaming"/> sends, including the whole of the sequence that ends
    /// an SD card log, then asks the device whether it is streaming. The firmware runs commands
    /// one at a time and answers the question only when the stop has finished, so the answer is
    /// about the stop and not about a moment before it.
    /// </para>
    /// <para>
    /// If the device says it is still streaming, which takes another connection restarting it,
    /// <see cref="IsStreaming"/> goes back to what it was. If it does not answer, the stop was
    /// sent and <see cref="IsStreaming"/> is <c>false</c>; call this again to ask again.
    /// </para>
    /// <para>
    /// If another caller of this object starts the stream again while this is waiting and the
    /// device answers that it is streaming, this ends as cancelled: the answer is about the new
    /// stream, which is left alone.
    /// </para>
    /// </remarks>
    public async Task StopStreamingAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureConnected();

        await RunExclusiveAsync(
            async ct =>
            {
                var (running, stopped) = _session.StopStreamingInAnyCase();

                await Task.Delay(StoppedStreamSettleDelay, Clock, ct).ConfigureAwait(false);

                var (isStreaming, reply) = await QueryStreamingStateAsync(
                    StoppedStateResponseTimeout, ct).ConfigureAwait(false);

                var command = ScpiMessageProducer.StopStreaming.Data;
                if (isStreaming == null)
                {
                    throw DeviceCommandFailedException.Unconfirmed(command, reply);
                }

                if (isStreaming.Value)
                {
                    if (!_session.TryMarkStopNotTaken(stopped, running))
                    {
                        EnsureConnected();

                        throw new OperationCanceledException(
                            "Another caller used the stream before the device had confirmed that it stopped.");
                    }

                    throw DeviceCommandFailedException.Contradicted(
                        command, "reports that it is still streaming", reply!);
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    #region Session state tracking for commands sent directly (issue #379)

    /// <summary>
    /// Sends a command, and keeps this device's view of the streaming session in step with it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="Send{T}"/> is public and is a perfectly ordinary way to drive a device — the
    /// example CLI does the whole job that way — but a session driven through it used to be
    /// completely invisible to this class: <see cref="IsStreaming"/> stayed <c>false</c> while
    /// data poured in, and the enabled-channel set stayed empty. That mattered once reconnect
    /// arrived (issue #379). <see cref="SessionCommandInterpreter"/> reads the commands that
    /// define a session, and <see cref="StreamingSessionController.SendTracked"/>
    /// applies what they imply — the same state <see cref="StartStreaming"/> /
    /// <see cref="StopStreaming"/> and <see cref="EnableChannel"/> would have set. See that
    /// method for exactly what equivalence with the typed API covers.
    /// </para>
    /// <para>
    /// Only those commands are interpreted, and only after the send itself has succeeded.
    /// Everything else passes through untouched.
    /// </para>
    /// <para>
    /// A stream start or stop that is held back behind an operation on another flow keeps its place
    /// among the ones that operation sends: a start that a later stop has overtaken is not sent, and
    /// a stop goes out ahead of a later start.
    /// </para>
    /// </remarks>
    /// <typeparam name="T">The type of the message data payload.</typeparam>
    /// <param name="message">The message to send.</param>
    public override void Send<T>(IOutboundMessage<T> message)
    {
        if (message is TrackedMessage tracked)
        {
            // A channel command, whose state its sender keeps.
            SendOrHoldBack(message, tracked.Command);
        }
        else if (message is IOutboundMessage<string> textCommand)
        {
            _session.SendTracked(textCommand.Data, session => SendOrHoldBack(message, session));
        }
        else
        {
            base.Send(message);
        }
    }

    #endregion

    #region Session restore after an automatic reconnect (issue #379)

    /// <inheritdoc />
    private protected override void CaptureSessionSnapshot() => _session.CaptureSessionSnapshot();

    /// <summary>
    /// Re-applies the enabled-channel set recorded at the drop and, if the policy says so,
    /// restarts a stream that was interrupted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// What to restore is <see cref="StreamingSessionSnapshot.PlanRestore"/>'s decision; this
    /// method owns the effects, and their order is the part that matters. See that method for
    /// why the enable set is replayed from the snapshot rather than read back off the channels.
    /// </para>
    /// <para>
    /// A resumed stream is a genuinely new session: timestamp reconstruction re-anchors and the
    /// gap detector resets, because the device's tick counter may well have restarted while it
    /// was away, and carrying the old anchor across would manufacture a nonsense gap.
    /// <see cref="DaqifiDevice.Reconnected"/> is the marker for the outage, and it carries its
    /// duration.
    /// </para>
    /// </remarks>
    private protected override Task<bool> RestoreSessionSnapshotAsync(
        ReconnectOptions options,
        CancellationToken cancellationToken)
        => _session.RestoreSessionSnapshotAsync(options, cancellationToken);

    #endregion

    /// <summary>
    /// The default bounded-buffer capacity (in samples) used by <see cref="StreamSamplesAsync"/>.
    /// </summary>
    public const int DefaultLiveSampleBufferCapacity = 4096;

    /// <summary>
    /// Gets the cumulative number of live samples dropped across all <see cref="StreamSamplesAsync"/>
    /// enumerations because a consumer could not keep up with the incoming rate (drop-oldest policy).
    /// A non-zero and growing value means a live consumer is too slow for the current stream rate.
    /// </summary>
    public long DroppedLiveSampleCount => _liveSampleStream.DroppedSampleCount;

    /// <summary>
    /// Enumerations currently subscribed to this device's channels. Internal test seam: it lets
    /// a test wait for a live consumer to actually be listening rather than sleep for a guessed
    /// interval, which is a race on a loaded machine.
    /// </summary>
    internal int LiveSubscriptionCount => _liveSampleStream.LiveSubscriptionCount;

    /// <summary>
    /// Exposes decoded live samples as an <see cref="IAsyncEnumerable{T}"/> for pull-based
    /// <c>await foreach</c> consumption with cancellation and backpressure — bringing the live path
    /// up to the same async-stream idiom the SD-card and export paths already use. Additive: the
    /// per-channel <see cref="IChannel.SampleReceived"/> and raw-frame events are unaffected.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Samples are buffered in a bounded channel with a <b>drop-oldest</b> overflow policy: if the
    /// consumer falls behind, the oldest buffered samples are discarded (memory never grows
    /// unbounded) and <see cref="DroppedLiveSampleCount"/> is incremented — the decode thread that
    /// produces samples is never blocked. Enumeration observes the channels present when it starts;
    /// cancelling <paramref name="cancellationToken"/> takes no further samples, yields the ones
    /// already buffered, then ends it (surfaced as <see cref="OperationCanceledException"/>) and
    /// unsubscribes, but does <b>not</b> stop the device's stream — call
    /// <see cref="StopStreaming"/> for that.
    /// </para>
    /// <para>
    /// <b>An enumeration is bound to the connected session it starts in</b> (issue #496), because
    /// samples only ever arrive on one. It ends as soon as the device stops being connected, after
    /// yielding whatever was already buffered:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// A teardown that was asked for — <see cref="DaqifiDevice.Disconnect"/>,
    /// <see cref="DaqifiDevice.DisconnectAsync"/>, or <see cref="DaqifiDevice.Dispose()"/> — ends
    /// the <c>await foreach</c> normally.
    /// </description></item>
    /// <item><description>
    /// A drop the caller did not ask for — an unplug, a WiFi loss, a reconnect that gives up —
    /// throws <see cref="DeviceNotConnectedException"/>. A cut-short acquisition must not be
    /// indistinguishable from a complete one.
    /// </description></item>
    /// <item><description>
    /// Starting an enumeration on a device that is not connected throws
    /// <see cref="DeviceNotConnectedException"/> on the first <c>MoveNextAsync</c>, rather than
    /// waiting for samples that cannot come.
    /// </description></item>
    /// </list>
    /// <para>
    /// Automatic reconnection (<see cref="DaqifiDevice.ReconnectOptions"/>) does <b>not</b> resume
    /// an enumeration: the drop ends it, and a caller that wants live samples from the restored
    /// session starts a new one once <see cref="DaqifiDevice.State"/> reads
    /// <see cref="DeviceState.Ready"/> again. Ending is what makes the outcome the same
    /// whether or not reconnect is enabled, and the restored session may not even be built from
    /// the same channel objects this enumeration subscribed to.
    /// </para>
    /// <para>
    /// This returns <see cref="LiveSampleStream"/>'s async iterator directly rather than wrapping
    /// it in one of its own, which is what keeps the two deferred behaviors a caller can observe
    /// exactly as they were: <c>WithCancellation</c> still reaches the iterator's own
    /// <c>[EnumeratorCancellation]</c> parameter, and an invalid <paramref name="bufferCapacity"/>
    /// still throws on the first <c>MoveNextAsync</c> rather than at the call.
    /// </para>
    /// </remarks>
    /// <param name="bufferCapacity">
    /// Bounded buffer capacity; defaults to <see cref="DefaultLiveSampleBufferCapacity"/> when null.
    /// </param>
    /// <param name="cancellationToken">Ends enumeration when cancelled.</param>
    /// <returns>An async stream of <see cref="LiveSample"/> (channel + decoded sample).</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferCapacity"/> is less than 1.</exception>
    /// <exception cref="DeviceNotConnectedException">
    /// The device is not connected when enumeration starts, or the connection was lost while it
    /// was running. Both are raised from <c>MoveNextAsync</c>, after any buffered samples.
    /// </exception>
    public IAsyncEnumerable<LiveSample> StreamSamplesAsync(
        int? bufferCapacity = null,
        CancellationToken cancellationToken = default)
        => _liveSampleStream.StreamSamplesAsync(bufferCapacity, cancellationToken);

    /// <summary>
    /// Ends what belongs to a session when the device stops being connected: the live-sample
    /// enumerations (issue #496), the recorded stream session, and the PWM state last sent.
    /// </summary>
    /// <remarks>
    /// Everything else the streaming device owns is either driven by inbound frames — which stop
    /// on their own — or torn down by the disconnect itself.
    /// </remarks>
    internal override void OnStateChanged(DeviceState previous, DeviceState current)
    {
        base.OnStateChanged(previous, current);

        _liveSampleStream.OnStateChanged(current);

        // The console keep-alive belongs to one session (issue #1105): a connect that brings one up
        // starts it, and anything that ends the session — a disconnect, a drop, a new connect, a
        // dispose — stops it before the session's transport is touched.
        lock (_consoleKeepAliveGate)
        {
            if (!DeviceLifecycleTable.IsLive(current))
            {
                _consoleKeepAlive.Stop();
            }
            else if (current == DeviceState.Connected
                && previous == DeviceState.Connecting
                && DeviceLifecycleTable.IsLive(State))
            {
                // State is read again because changes made on two threads can be announced out of
                // order: a drop that a watchdog reported before this connect was announced has
                // already stopped a loop that this would otherwise start for a dead session.
                _consoleKeepAlive.Start(_consoleKeepAliveInterval);
            }
        }

        // Ahead of the teardown too, which waits for the operation that runs.
        if (current == DeviceState.Disconnecting || !current.IsConnected())
        {
            _pulseMeasurement?.OnConnectionEnding();
        }

        if (current.IsConnected())
        {
            return;
        }

        // Clear the "already-sent" PWM frequency cache on any transition to a state without a
        // session — an intentional Disconnected as well as an unexpected drop (which sets Lost, not
        // Disconnected) and the Retrying/Failed states. After any of these the device's runtime
        // PWM state is no longer trustworthy, so a reconnect on the same instance must re-send.
        // See #345.
        _channelControl.ResetSentPwmFrequency();

        // The same goes for which channels are in PWM mode (#945).
        _channelControl.ResetPwmEnabled();

        // A voltage that was staged and not latched is not for the next connection either (#1343).
        _channelControl.DropStagedVoltages();

        // The stream session ends with the connection too, for the same reason: nothing stopped
        // it, and what the device does from here is unknown. See #940.
        _session.EndSessionOnConnectionEnd();

        // A reboot that started on this connection sends nothing more (owner review on #1172).
        // Every state without a session moves it, Connecting included, so the move always lands
        // before a new connection builds its producer.
        lock (_connectionGenerationGate)
        {
            Interlocked.Increment(ref _connectionGeneration);
        }

        // And an SD download in flight fails within about a second rather than at its idle timeout or deadline:
        // nothing more of the file can arrive (#1102). Only a signal here; the download does the
        // rest on its own thread. A stream an unfinished SD format paused belongs to this
        // connection too: a later one must not resume it (owner review on #1138).
        _sdCardOperations?.OnConnectionEnded();
    }

    /// <inheritdoc />
    internal override void OnSerialNumberReported(string serialNumber, int? readOn)
    {
        base.OnSerialNumberReported(serialNumber, readOn);

        // Null only if a status arrives during construction, before the collaborator exists.
        _sdCardOperations?.OnBoardIdentified(serialNumber, readOn);
    }

    /// <inheritdoc />
    /// <remarks>The SD collaborator's connection counter, the one an unfinished format is bound to.</remarks>
    internal override int StatusConnectionStamp => _sdCardOperations?.ConnectionGeneration ?? 0;

    /// <inheritdoc />
    internal override void ReleaseDerivedResources()
    {
        base.ReleaseDerivedResources();
        _liveSampleStream?.OnDeviceReleased();
        _consoleKeepAlive?.Stop();
    }

    /// <summary>
    /// Handles a streaming data frame by handing it to <see cref="StreamFrameDecoder"/>, which
    /// screens out the frames the device should not have sent, then re-raises what survives for
    /// raw-frame consumers (via the base implementation) and, while streaming, decodes it into
    /// per-channel samples that drive <see cref="IChannel.SampleReceived"/>.
    /// </summary>
    /// <remarks>
    /// Screening covers both consumer paths, which is the whole point of issue #425. The
    /// per-channel decode has guarded against the firmware's malformed leading frame since
    /// issue #351, but the raw <see cref="DaqifiDevice.MessageReceived"/> event was still handed
    /// the frame verbatim — and that is the path most callers actually use, including the
    /// example CLI, whose offline export inferred a channel count of one from it and truncated
    /// every sample that followed. Whatever is unfit for the decoded path is unfit for the raw
    /// one; both are gated together, and every drop is reported through
    /// <see cref="StreamFrameDiscarded"/>.
    /// </remarks>
    /// <param name="message">The streaming message from the device.</param>
    protected override void OnStreamMessageReceived(DaqifiOutMessage message)
    {
        // Frames arrive on the one reader thread, so a plain increment is enough; the keep-alive
        // only asks whether the count moved (issue #1105).
        _inboundFrameCount++;
        _frameDecoder.ProcessFrame(message);
    }

    internal override void OnTornFrame(int analogCount) => _frameDecoder.ReportTornFrame(analogCount);

    /// <summary>
    /// Raises <see cref="StreamFrameDiscarded"/> for a frame the decoder withheld. Subscriber
    /// exceptions are isolated, mirroring <see cref="RaiseGapDetected"/>.
    /// </summary>
    /// <remarks>
    /// Kept on the device rather than moved into <see cref="StreamFrameDecoder"/> so the event's
    /// <c>sender</c> stays the device a subscriber attached to. The decoder counts the discard
    /// before calling this, so <see cref="DiscardedStreamFrameCount"/> read inside a handler
    /// still already includes the frame being reported.
    /// </remarks>
    /// <param name="e">The discard to report.</param>
    private void RaiseStreamFrameDiscarded(StreamFrameDiscardedEventArgs e) =>
        EventRaiser.Raise(StreamFrameDiscarded, this, e, nameof(StreamFrameDiscarded), TraceSubscriberError);

    /// <summary>
    /// Raises <see cref="GapDetected"/>, isolating the decode pipeline from a subscriber
    /// exception so a throwing handler cannot skip this frame's per-channel decode (which the
    /// per-frame catch in <see cref="StreamFrameDecoder.EmitStreamFrame"/> would then drop). Mirrors
    /// <c>DaqifiDevice.RaiseClassifiedEvent</c>.
    /// </summary>
    private void RaiseGapDetected(TimestampGapEventArgs args) =>
        EventRaiser.Raise(GapDetected, this, args, nameof(GapDetected), TraceSubscriberError);

    /// <summary>
    /// Raises <see cref="StreamFrameDecoded"/>, calling each subscriber on its own so one that
    /// throws costs neither the others nor the frames that follow (issue #560).
    /// </summary>
    /// <param name="args">The decoded frame to report.</param>
    private void RaiseStreamFrameDecoded(StreamFrameDecodedEventArgs args) =>
        EventRaiser.Raise(StreamFrameDecoded, this, args, nameof(StreamFrameDecoded), TraceSubscriberError);

    /// <summary>
    /// Raises <see cref="ChannelStateChanged"/>, calling each subscriber on its own so one that
    /// throws costs neither the others nor the command that caused the change.
    /// </summary>
    /// <param name="args">The change to report.</param>
    private void RaiseChannelStateChanged(ChannelStateChangedEventArgs args) =>
        EventRaiser.Raise(ChannelStateChanged, this, args, nameof(ChannelStateChanged), TraceSubscriberError);

    /// <summary>
    /// Traces a subscriber that threw. The line is composed inside the guard: the exception came
    /// from a subscriber, so rendering it is no safer than raising to it, and a throwing
    /// <c>ToString</c> must not escape. Same reason as <c>SerialStreamTransport.HandleConnectionLost</c>.
    /// </summary>
    private static void TraceSubscriberError(DaqifiStreamingDevice device, string eventName, Exception error) =>
        SafeTrace(() => $"[{eventName}] Subscriber threw: {error}");

    /// <inheritdoc />
    public void EnableChannel(IChannel channel) => _channelControl.EnableChannel(channel);

    /// <inheritdoc />
    public void EnableChannels(IEnumerable<IChannel> channels) => _channelControl.EnableChannels(channels);

    /// <inheritdoc />
    public void DisableChannel(IChannel channel) => _channelControl.DisableChannel(channel);

    /// <inheritdoc />
    public void DisableAllChannels() => _channelControl.DisableAllChannels();

    /// <inheritdoc />
    public void SetDioDirection(IDigitalChannel channel, ChannelDirection direction)
        => _channelControl.SetDioDirection(channel, direction);

    /// <inheritdoc />
    public void SetDioValue(IDigitalChannel channel, bool value) => _channelControl.SetDioValue(channel, value);

    /// <summary>
    /// Asks the board for the level of its digital terminals now. For an output this is the level that the board
    /// drives, also when an earlier connection or another program set it. The status that a connect reads gives the
    /// direction of a terminal and not its level.
    /// </summary>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>
    /// The numbers of the terminals (<see cref="IChannel.ChannelNumber"/>) that are high. A terminal that the board
    /// uses for something else, such as SPI, is never in it.
    /// </returns>
    /// <exception cref="DeviceNotConnectedException">The device is not connected.</exception>
    /// <exception cref="InvalidOperationException">The device streams or logs to its SD card.</exception>
    /// <exception cref="DeviceCommandFailedException">The board gave no level.</exception>
    public Task<IReadOnlySet<int>> GetHighDigitalChannelsAsync(CancellationToken cancellationToken = default)
        => DigitalLevelReader.ReadAsync(this, cancellationToken);

    /// <summary>
    /// The PWM frequency floor Core assumes when the device does not state a trustworthy one:
    /// firmware before v3.9.0, or a device whose capability document has not been read. Below
    /// this the firmware's 16-bit period register silently wraps and the output runs in the
    /// kilohertz range.
    /// </summary>
    /// <remarks>
    /// The real floor depends on the peripheral clock the unit runs at
    /// (ceil(PBCLK3 / 256 / 65535)), so this fixed value can be off by a hertz or two in either
    /// direction on some units. Firmware v3.9.0 and newer report the real value; use
    /// <see cref="PwmFrequencyFloorHz"/> for the floor that applies to the connected device.
    /// </remarks>
    public const int MinimumPwmFrequencyHz = 6;

    /// <inheritdoc />
    public int PwmFrequencyFloorHz => _channelControl.PwmFrequencyFloorHz;

    /// <summary>
    /// The highest PWM frequency the device advertises (full duty resolution is retained
    /// well past this, so the advertised cap is the binding limit).
    /// </summary>
    public const int MaximumPwmFrequencyHz = 50_000;

    /// <summary>
    /// Default device-wide PWM frequency, in hertz, used until a frequency has been
    /// commanded via <see cref="SetPwmFrequency"/>.
    /// </summary>
    public const int DefaultPwmFrequencyHz = 1_000;

    /// <summary>
    /// Gets the last commanded device-wide PWM frequency in hertz. Local bookkeeping
    /// mirroring <see cref="SetPwmFrequency"/>; defaults to <see cref="DefaultPwmFrequencyHz"/>
    /// (a commandable value) until a frequency has been set this session.
    /// </summary>
    public int PwmFrequencyHz => _channelControl.PwmFrequencyHz;

    /// <inheritdoc />
    public void SetPwmEnabled(IDigitalChannel channel, bool enabled) => _channelControl.SetPwmEnabled(channel, enabled);

    /// <inheritdoc />
    public void SetPwmDutyCycle(IDigitalChannel channel, int dutyCyclePercent)
        => _channelControl.SetPwmDutyCycle(channel, dutyCyclePercent);

    /// <inheritdoc />
    public void SetPwmFrequency(int frequencyHz) => _channelControl.SetPwmFrequency(frequencyHz);

    /// <inheritdoc />
    public Task SetFriendlyNameAsync(string name, CancellationToken cancellationToken = default)
        => _administration.SetFriendlyNameAsync(name, cancellationToken);

    /// <inheritdoc />
    public Task SetIdentifyAsync(bool enabled, CancellationToken cancellationToken = default)
        => _administration.SetIdentifyAsync(enabled, cancellationToken);

    /// <inheritdoc />
    public Task<bool> GetIdentifyAsync(CancellationToken cancellationToken = default)
        => _administration.GetIdentifyAsync(cancellationToken);

    /// <inheritdoc />
    public Task StartPulseCounterAsync(IDigitalChannel channel, CancellationToken cancellationToken = default)
        => _pulseMeasurement.StartCounterAsync(channel, cancellationToken);

    /// <inheritdoc />
    public Task StopPulseCounterAsync(IDigitalChannel channel, CancellationToken cancellationToken = default)
        => _pulseMeasurement.StopCounterAsync(channel, cancellationToken);

    /// <inheritdoc />
    public Task ResetPulseCountAsync(IDigitalChannel channel, CancellationToken cancellationToken = default)
        => _pulseMeasurement.ResetCountAsync(channel, cancellationToken);

    /// <inheritdoc />
    public Task<long?> GetPulseCountAsync(IDigitalChannel channel, CancellationToken cancellationToken = default)
        => _pulseMeasurement.GetCountAsync(channel, cancellationToken);

    /// <inheritdoc />
    public Task<double> MeasureFrequencyHzAsync(
        IDigitalChannel channel, TimeSpan? gate = null, CancellationToken cancellationToken = default)
        => _pulseMeasurement.MeasureFrequencyAsync(channel, gate, cancellationToken);

    /// <inheritdoc />
    public Task<double> MeasurePeriodMicrosecondsAsync(IDigitalChannel channel, CancellationToken cancellationToken = default)
        => _pulseMeasurement.MeasurePeriodAsync(channel, cancellationToken);

    /// <inheritdoc />
    public Task<double> MeasurePulseWidthMicrosecondsAsync(
        IDigitalChannel channel, bool high = true, CancellationToken cancellationToken = default)
        => _pulseMeasurement.MeasurePulseWidthAsync(channel, high, cancellationToken);

    /// <inheritdoc />
    public Task<double> MeasureDutyCyclePercentAsync(IDigitalChannel channel, CancellationToken cancellationToken = default)
        => _pulseMeasurement.MeasureDutyCycleAsync(channel, cancellationToken);

    /// <inheritdoc />
    public void SetAnalogOutput(IAnalogOutputChannel channel, double voltage)
        => _channelControl.SetAnalogOutput(channel, voltage);

    /// <inheritdoc />
    public void StageAnalogOutput(IAnalogOutputChannel channel, double voltage)
        => _channelControl.StageAnalogOutput(channel, voltage);

    /// <inheritdoc />
    public void LatchAnalogOutputs() => _channelControl.LatchAnalogOutputs();

    /// <inheritdoc />
    public Task<double> GetAnalogOutputAsync(IAnalogOutputChannel channel, CancellationToken cancellationToken = default)
        => _channelControl.GetAnalogOutputAsync(channel, cancellationToken);

    /// <inheritdoc />
    public void Reboot() => _administration.Reboot(RebootBusyWait);

    /// <summary>
    /// How long <see cref="Reboot"/> waits for another caller's exclusive operation. The same as the
    /// wait of the disconnect that follows it. Overridable so a test need not wait it out.
    /// </summary>
    internal virtual TimeSpan RebootBusyWait => TimeSpan.FromSeconds(10);

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// The verdict is the error queue's (issue #1169). A device that accepts the reboot never
    /// answers anything sent after it, and drops its link 0.6 to 0.7 s later; a device that
    /// refused it answers the <c>SYSTem:ERRor?</c> sent behind it. So silence, or the link
    /// dropping, means the reboot was accepted, and an answer means the device is still there:
    /// a non-zero code is its refusal, and <c>0,"No error"</c> contradicts the reboot.
    /// </para>
    /// <para>
    /// The queue is drained first, so the entry the query pops is the reboot's own. Today's
    /// firmware also prints an acknowledgement before it resets, which daqifi-nyquist-firmware#1274
    /// removes; it decides nothing, so an answer to the query fails the reboot even when it
    /// follows the acknowledgement.
    /// </para>
    /// </remarks>
    public async Task RebootAsync(CancellationToken cancellationToken = default)
    {
        // Cancellation is checked before validation, matching every other ...Async member on
        // this class: a pre-cancelled token must surface as OperationCanceledException even on
        // a disconnected device, not be masked by DeviceNotConnectedException.
        cancellationToken.ThrowIfCancellationRequested();

        // Read before the wait for exclusive access, and checked ahead of everything sent below:
        // a board that replaced this one while the reboot waited or drained is sent nothing
        // (owner review on #1172).
        var connection = Volatile.Read(ref _connectionGeneration);
        EnsureConnected();

        var command = ScpiMessageProducer.RebootDevice;
        var sent = false;
        IReadOnlyList<string> lines = Array.Empty<string>();
        var queueEmptied = false;

        try
        {
            await RunExclusiveAsync(
                async ct =>
                {
                    var responseTimeout = RebootResponseTimeout;
                    if (IsStreaming)
                    {
                        // Only the stop itself: the rest of what ends an SD log configures a
                        // device that is about to lose that configuration.
                        SendOnConnection(connection, ScpiMessageProducer.StopStreaming);
                        await Task.Delay(StoppedStreamSettleDelay, Clock, ct).ConfigureAwait(false);
                        responseTimeout = StoppedStateResponseTimeout;
                    }

                    var drain = await DrainErrorQueueUntilEmptyAsync(
                        RebootErrorQueueDrainCap,
                        firstResponseTimeout: null,
                        ct,
                        sendQuery: query => SendOnConnection(connection, query)).ConfigureAwait(false);
                    queueEmptied = drain.ReachedEmpty;

                    lines = await ExecuteTextCommandAsync(
                        () =>
                        {
                            // Checked and sent under the gate the generation moves under, so no
                            // connection can end between a check and the send after it: nothing
                            // here reaches a connection other than the one the reboot started on.
                            lock (_connectionGenerationGate)
                            {
                                EnsureSameConnection(connection);
                                Send(command);
                                sent = true;

                                // Again, for an end reported on this thread by the send itself,
                                // which the gate lets through.
                                EnsureSameConnection(connection);
                                Send(ScpiMessageProducer.GetSystemError);
                            }
                        },
                        responseTimeout: responseTimeout,
                        cancellationToken: ct).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (sent
            && ex is TransportNotConnectedException or DeviceNotConnectedException
            && !cancellationToken.IsCancellationRequested)
        {
            // The device drops its link while restarting: that is the reboot happening, whether
            // the transport or the device's own connection guard is the one that saw it.
            await DisconnectIfSameConnectionAsync(connection).ConfigureAwait(false);
            return;
        }
        catch when (sent)
        {
            // The command is out, so the device is most likely restarting, and what this object
            // has is a connection to a device that will not be there.
            await DisconnectIfSameConnectionAsync(connection).ConfigureAwait(false);
            throw;
        }

        if (Volatile.Read(ref _connectionGeneration) != connection)
        {
            // The original's connection ended after it was sent the reboot, so whatever answered
            // was the board that replaced it, and that board is left as it is.
            return;
        }

        // The queue's answer decides, whatever else was printed: today's firmware writes
        // "System reset initiated" before it resets, but a device that then answers the query
        // behind the reboot is still there (owner review on #1172).
        var verdict = ErrorQueueVerdict.ReadAfterDrain(lines, queueEmptied);
        if (verdict.IsRefusal && verdict.ErrorCode is { } code)
        {
            throw new DeviceCommandFailedException(command.Data, code, verdict.ErrorLine!);
        }

        // Any other answer, including a refusal that cannot be pinned on the reboot because
        // the drain stopped early, says the device is still there and nothing about why.
        var answer = verdict.ErrorLine
            ?? lines.LastOrDefault(ScpiResponseClassifier.IsSystemErrorReplyLine)?.Trim();
        if (answer != null)
        {
            throw DeviceCommandFailedException.Contradicted(
                command.Data, "answered a query instead of restarting", answer);
        }

        // The device drops its link while restarting, so tear down the local connection —
        // without blocking the caller, unlike Reboot()'s synchronous Disconnect().
        await DisconnectIfSameConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends <paramref name="message"/>, but only on the connection a reboot started on: checked
    /// and sent under <see cref="_connectionGenerationGate"/>, so no connection can end in between
    /// (owner review on #1172).
    /// </summary>
    /// <param name="connection">The <see cref="_connectionGeneration"/> the reboot read at its start.</param>
    /// <param name="message">The command to send.</param>
    private void SendOnConnection(int connection, IOutboundMessage<string> message)
    {
        lock (_connectionGenerationGate)
        {
            EnsureSameConnection(connection);
            Send(message);
        }
    }

    /// <summary>
    /// Throws <see cref="DeviceNotConnectedException"/> once the connection a reboot started on
    /// has ended, whether or not another has taken its place.
    /// </summary>
    /// <param name="connection">The <see cref="_connectionGeneration"/> the reboot read at its start.</param>
    private void EnsureSameConnection(int connection)
    {
        if (Volatile.Read(ref _connectionGeneration) != connection)
        {
            throw new DeviceNotConnectedException(
                "The connection this reboot started on ended before the reboot finished; nothing more was sent to the device.");
        }
    }

    /// <summary>
    /// Tears down the connection a reboot was sent on, unless it has already ended: whatever
    /// state that left the device in, or a board that has replaced the original since, is left
    /// as it is. Asked under the lifecycle ownership a connect also needs, so a reconnect that
    /// completes meanwhile is never the one torn down (owner review on #1172).
    /// </summary>
    /// <param name="connection">The <see cref="_connectionGeneration"/> the reboot read at its start.</param>
    /// <param name="cancellationToken">Shortens the courtesy wait, as for <see cref="DaqifiDevice.DisconnectAsync"/>.</param>
    private Task DisconnectIfSameConnectionAsync(int connection, CancellationToken cancellationToken = default) =>
        DisconnectSessionAsync(() => Volatile.Read(ref _connectionGeneration) == connection, cancellationToken);

    /// <inheritdoc />
    public Task SaveAdcCalibrationAsync(CancellationToken cancellationToken = default)
        => _administration.SaveAdcCalibrationAsync(cancellationToken);

    /// <inheritdoc />
    public Task LoadAdcCalibrationAsync(CancellationToken cancellationToken = default)
        => _administration.LoadAdcCalibrationAsync(cancellationToken);

    /// <inheritdoc />
    public Task SetAdcCalibrationSlopeAsync(int channelNumber, double slope, CancellationToken cancellationToken = default)
        => _administration.SetAdcCalibrationSlopeAsync(channelNumber, slope, cancellationToken);

    /// <inheritdoc />
    public Task SetAdcCalibrationOffsetAsync(int channelNumber, double offset, CancellationToken cancellationToken = default)
        => _administration.SetAdcCalibrationOffsetAsync(channelNumber, offset, cancellationToken);

    /// <inheritdoc />
    public Task SaveFactoryAdcCalibrationAsync(CancellationToken cancellationToken = default)
        => _administration.SaveFactoryAdcCalibrationAsync(cancellationToken);

    /// <inheritdoc />
    public Task LoadFactoryAdcCalibrationAsync(CancellationToken cancellationToken = default)
        => _administration.LoadFactoryAdcCalibrationAsync(cancellationToken);

    /// <inheritdoc />
    public Task UseAdcCalibrationAsync(AdcCalibrationBank bank, CancellationToken cancellationToken = default)
        => _administration.UseAdcCalibrationAsync(bank, cancellationToken);

    /// <inheritdoc />
    public Task<AdcCalibrationBackup> ReadAdcCalibrationAsync(CancellationToken cancellationToken = default)
        => _calibrationBackup.ReadAsync(cancellationToken);

    /// <inheritdoc />
    public Task<AdcCalibrationRestoreResult> RestoreAdcCalibrationAsync(
        AdcCalibrationBackup backup, CancellationToken cancellationToken = default)
        => _calibrationBackup.RestoreAsync(backup, cancellationToken);

    /// <inheritdoc />
    public Task SaveVoltagePrecisionAsync(CancellationToken cancellationToken = default)
        => _administration.SaveVoltagePrecisionAsync(cancellationToken);

    /// <inheritdoc />
    public Task LoadVoltagePrecisionAsync(CancellationToken cancellationToken = default)
        => _administration.LoadVoltagePrecisionAsync(cancellationToken);


    // -----------------------------------------------------------------
    // Delegation to the operation collaborators.
    //
    // Each block below was lifted out of this class wholesale (#344); what
    // remains is the public surface, unchanged, forwarding to the object
    // that now owns the implementation. The collaborators reach back
    // through IDeviceOperationHost, implemented explicitly at the bottom of
    // this file, so every call still passes through this device's own
    // virtual members and any subclass override of them.
    // -----------------------------------------------------------------

    /// <summary>The streaming session: the flag, the rate, start/stop, raw-command tracking and reconnect restore.</summary>
    private StreamingSessionController _session = null!;

    /// <summary>The streaming hot path: frame screening, timestamps, gaps, per-channel decode.</summary>
    private StreamFrameDecoder _frameDecoder = null!;

    /// <summary>The pull-based live-sample view: bounded buffer, drop-oldest, drop counter.</summary>
    private LiveSampleStream _liveSampleStream = null!;

    /// <summary>Channel enable/disable, DIO, PWM and analog output (<see cref="IStreamingDevice"/>).</summary>
    private ChannelControlOperations _channelControl = null!;

    /// <summary>Reboot, ADC calibration banks, voltage precision and the friendly-name write.</summary>
    private DeviceAdministrationOperations _administration = null!;

    /// <summary>Pulse counters and signal measurements (<see cref="IPulseMeasurement"/>).</summary>
    private PulseMeasurementOperations _pulseMeasurement = null!;

    /// <summary>Reads and restores the stored calibration (<see cref="IAdcCalibrationBackup"/>).</summary>
    private AdcCalibrationBackupOperations _calibrationBackup = null!;
    private WakeOperations _wake = null!;

    /// <summary>WiFi/LAN configuration (<see cref="INetworkConfigurable"/>).</summary>
    private NetworkConfigurationOperations _networkOperations = null!;

    /// <summary>Live WiFi link state and active mode (<see cref="IWifiLinkStatusProvider"/>).</summary>
    private WifiLinkStatusOperations _wifiLinkStatusOperations = null!;

    /// <summary>SD card operations (<see cref="ISdCardOperations"/>) and the shared-SPI handover.</summary>
    private SdCardOperations _sdCardOperations = null!;

    /// <summary>WiFi module chip info (<see cref="IWifiChipInfoProvider"/>).</summary>
    private WifiChipInfoOperations _wifiChipInfoOperations = null!;

    /// <summary>Device diagnostics (<see cref="IDeviceDiagnostics"/>).</summary>
    private DeviceDiagnosticsOperations _diagnosticsOperations = null!;

    #region INetworkConfigurable

    /// <inheritdoc />
    /// <remarks>
    /// Runs under <see cref="DaqifiDevice.RunExclusiveAsync(Func{CancellationToken, Task}, CancellationToken)"/>:
    /// the reconfiguration is a dozen sends that only make sense as one sequence — another
    /// caller's commands must not land between the staged settings, the save and the apply, nor
    /// restart the stream it stopped — followed by the WiFi module's restart window, which other
    /// callers' queries would otherwise run into. Their sends are deferred and their text queries
    /// wait until it finishes, about two seconds.
    /// </remarks>
    public async Task UpdateNetworkConfigurationAsync(NetworkConfiguration configuration, CancellationToken cancellationToken = default)
    {
        // Checked before the lock wait so they surface exactly as they did before it: a
        // pre-cancelled token as OperationCanceledException rather than the lock wait's
        // TaskCanceledException, and an invalid configuration (null, or an SSID or passphrase the
        // device cannot store) ahead of either.
        NetworkConfigurationOperations.ThrowIfInvalid(configuration);
        cancellationToken.ThrowIfCancellationRequested();

        await RunExclusiveAsync(ct => _networkOperations.UpdateNetworkConfigurationAsync(configuration, ct), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task LoadNetworkConfigurationAsync(CancellationToken cancellationToken = default)
        => _networkOperations.LoadNetworkConfigurationAsync(cancellationToken);

    /// <inheritdoc />
    public Task FactoryResetNetworkAsync(CancellationToken cancellationToken = default)
        => _networkOperations.FactoryResetNetworkAsync(cancellationToken);

    #endregion

    #region IWifiLinkStatusProvider

    // Each query drains the error queue, then sends itself and SYSTem:ERRor? in one exchange, all
    // under RunExclusiveAsync, so the verdict it reads is its own (#1162). The collaborator takes
    // the lock itself.

    /// <inheritdoc />
    public Task<WifiLinkState> GetWifiLinkStateAsync(CancellationToken cancellationToken = default)
        => _wifiLinkStatusOperations.GetWifiLinkStateAsync(cancellationToken);

    /// <inheritdoc />
    public Task<WifiMode?> GetActiveWifiModeAsync(CancellationToken cancellationToken = default)
        => _wifiLinkStatusOperations.GetActiveWifiModeAsync(cancellationToken);

    /// <inheritdoc />
    public Task<IPAddress?> GetActiveIpAddressAsync(CancellationToken cancellationToken = default)
        => _wifiLinkStatusOperations.GetActiveIpAddressAsync(cancellationToken);

    #endregion

    #region ISdCardOperations

    /// <inheritdoc />
    public Task<IReadOnlyList<SdCardFileInfo>> GetSdCardFilesAsync(CancellationToken cancellationToken = default)
        => _sdCardOperations.GetSdCardFilesAsync(cancellationToken);

    /// <inheritdoc />
    Task<IReadOnlyList<SdCardFileInfo>> ISdCardOperations.GetSdCardFilesWithManifestsAsync(CancellationToken cancellationToken)
        => _sdCardOperations.GetSdCardFilesWithManifestsAsync(cancellationToken);

    /// <inheritdoc />
    public Task<SdCardStorageInfo> GetSdCardStorageAsync(CancellationToken cancellationToken = default)
        => _sdCardOperations.GetSdCardStorageAsync(cancellationToken);

    /// <inheritdoc />
    public Task<SdCardSpaceCheckResult> CheckSdCardSpaceAsync(
        SdCardCaptureEstimate? plannedCapture = null,
        long minimumFreeBytes = SdCardSpaceCheck.DefaultMinimumFreeBytes,
        CancellationToken cancellationToken = default)
        => _sdCardOperations.CheckSdCardSpaceAsync(plannedCapture, minimumFreeBytes, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// Runs under <see cref="DaqifiDevice.RunExclusiveAsync(Func{CancellationToken, Task}, CancellationToken)"/>,
    /// because it takes the same gate as <see cref="SetSdCardCrcProtectionAsync"/> and has to
    /// take it in the same order relative to the operation lock.
    /// </remarks>
    public Task SetSdCardMinimumFreeSpaceAsync(long bytes, CancellationToken cancellationToken = default)
        => RunExclusiveAsync(ct => _sdCardOperations.SetSdCardMinimumFreeSpaceAsync(bytes, ct), cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// Runs under the device's exclusive operation lock: the error queue is read empty before the
    /// set, and the <c>SYSTem:ERRor?</c> after it pops the set's own verdict (issue #1170), which
    /// holds only if no other caller can drain the queue or add to it in between. Other callers'
    /// text queries wait for the change, a second or two.
    /// </remarks>
    public Task<SdCardCrcProtectionResult> SetSdCardCrcProtectionAsync(bool enabled, CancellationToken cancellationToken = default)
        => _sdCardOperations.SetSdCardCrcProtectionAsync(enabled, cancellationToken);

    /// <inheritdoc />
    public Task<bool> GetSdCardCrcProtectionAsync(CancellationToken cancellationToken = default)
        => _sdCardOperations.GetSdCardCrcProtectionAsync(cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// Runs under <see cref="DaqifiDevice.RunExclusiveAsync{TResult}(Func{CancellationToken, Task{TResult}}, CancellationToken)"/>:
    /// the start reads the error queue before and after its commands (issue #1086), and another
    /// caller's query between them could take the start's error off the queue or add its own. A
    /// channel change from another caller is deferred until the start has finished, so it cannot
    /// slip between the channel set the start records and the stream start (issue #1100).
    /// </remarks>
#pragma warning disable RS0027 // Shipped before the overload with overwrite, which takes every parameter as required, so a call that leaves options out cannot be ambiguous.
    public Task<SdCardRecording> StartSdCardLoggingAsync(string? fileName = null, SdCardLogFormat format = SdCardLogFormat.Protobuf, CancellationToken cancellationToken = default)
        => StartSdCardLoggingAsync(fileName, format, overwrite: false, cancellationToken);
#pragma warning restore RS0027

    /// <inheritdoc />
    /// <remarks>Runs under the exclusive operation lock, as the other overload does.</remarks>
    public async Task<SdCardRecording> StartSdCardLoggingAsync(string? fileName, SdCardLogFormat format, bool overwrite, CancellationToken cancellationToken)
    {
        // Before the lock wait, so a pre-cancelled token surfaces as OperationCanceledException
        // rather than the lock wait's TaskCanceledException, as it did before the lock.
        cancellationToken.ThrowIfCancellationRequested();

        return await RunExclusiveAsync(ct => _sdCardOperations.StartSdCardLoggingAsync(fileName, format, ct, overwrite), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The device is asked first whose stream it runs, which takes a few hundred milliseconds, or up to
    /// 2.5 seconds when it gives no answer. Without a clear answer the stop is sent. It is sent without
    /// a question while another operation has the device, and when this object records no log.
    /// </remarks>
    public Task StopSdCardLoggingAsync(CancellationToken cancellationToken = default)
        => _sdCardOperations.StopSdCardLoggingAsync(cancellationToken);

    /// <inheritdoc />
    public Task DeleteSdCardFileAsync(string fileName, CancellationToken cancellationToken = default)
        => _sdCardOperations.DeleteSdCardFileAsync(fileName, cancellationToken);

    /// <inheritdoc />
    public Task FormatSdCardAsync(CancellationToken cancellationToken = default)
        => _sdCardOperations.FormatSdCardAsync(cancellationToken);

    /// <inheritdoc />
#pragma warning disable RS0027 // Shipped before the SdCardDownloadOptions overload, which takes every parameter as required, so a call that leaves options out cannot bind to it.
    public Task<SdCardDownloadResult> DownloadSdCardFileAsync(
        string fileName,
        Stream destinationStream,
        IProgress<SdCardTransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
#pragma warning restore RS0027
        => _sdCardOperations.DownloadSdCardFileAsync(fileName, destinationStream, progress, cancellationToken);

    /// <inheritdoc />
    public Task<SdCardDownloadResult> DownloadSdCardFileAsync(
        string fileName,
        Stream destinationStream,
        IProgress<SdCardTransferProgress>? progress,
        SdCardDownloadOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        return _sdCardOperations.DownloadSdCardFileAsync(fileName, destinationStream, progress, options, cancellationToken);
    }

    /// <inheritdoc />
#pragma warning disable RS0027 // Shipped before the SdCardDownloadOptions overload, which takes every parameter as required, so a call that leaves options out cannot bind to it.
    public Task<SdCardDownloadResult> DownloadSdCardFileAsync(
        string fileName,
        IProgress<SdCardTransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
#pragma warning restore RS0027
        => _sdCardOperations.DownloadSdCardFileAsync(fileName, progress, cancellationToken);

    /// <inheritdoc />
    public Task<SdCardDownloadResult> DownloadSdCardFileAsync(
        string fileName,
        IProgress<SdCardTransferProgress>? progress,
        SdCardDownloadOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        return _sdCardOperations.DownloadSdCardFileAsync(fileName, progress, options, cancellationToken);
    }

    /// <inheritdoc />
    public void PrepareSdInterface() => _sdCardOperations.PrepareSdInterface();

    /// <inheritdoc />
    public void PrepareWifiInterface() => _sdCardOperations.PrepareWifiInterface();

    /// <summary>
    /// Raises the <see cref="LowSdSpaceWarning"/> event.
    /// </summary>
    /// <param name="e">The warning event arguments.</param>
    /// <remarks>
    /// Stays on the device rather than moving with the space check that triggers it: the event
    /// is part of this device's public surface, so subscribers must keep seeing this device as
    /// the <c>sender</c>, and a subclass override must keep intercepting it.
    /// </remarks>
    private protected virtual void OnLowSdSpaceWarning(LowSdSpaceWarningEventArgs e) =>
        EventRaiser.Raise(LowSdSpaceWarning, this, e, nameof(LowSdSpaceWarning), TraceSubscriberError);

    /// <summary>
    /// How long one
    /// <see cref="DownloadSdCardFileAsync(string, Stream, IProgress{SdCardTransferProgress}?, CancellationToken)"/>
    /// call may go on with no more of the file arriving, covering every GET attempt. This is the
    /// per-transfer limit the receiver has always applied; what #399 changed is that the
    /// download now enforces it itself instead of trusting whatever the transfer is parked in
    /// to notice a cancellation token.
    /// </summary>
    /// <remarks>Virtual only as a test seam — a 30-minute budget is not unit-testable.</remarks>
    internal virtual TimeSpan SdCardDownloadTimeout => TimeSpan.FromMinutes(30);

    /// <summary>
    /// How long a download may go without receiving a single byte before it is declared
    /// stalled. Bounds a WiFi/TCP transfer whose device stopped answering, which the socket
    /// itself never reports (see <see cref="SdCardFileReceiver.DefaultIdleTimeout"/>).
    /// </summary>
    /// <remarks>Virtual only as a test seam — a 20-second window is not unit-testable.</remarks>
    internal virtual TimeSpan SdCardTransferIdleTimeout => SdCardFileReceiver.DefaultIdleTimeout;

    /// <summary>
    /// Whether a <c>ReadAsync</c> on the transport's stream cannot be cancelled once it has
    /// started. True for a serial port on Windows, where it ends only when the device sends a byte
    /// (issue #1220).
    /// </summary>
    /// <remarks>Virtual only as a test seam — no test has a Windows serial port.</remarks>
    internal virtual bool AsyncReadsIgnoreCancellation =>
        OperatingSystem.IsWindows() && Transport is SerialStreamTransport;

    /// <summary>
    /// How long to wait after switching the shared SPI bus between the LAN and the SD card, so
    /// the firmware can finish the switch before the next command arrives.
    /// </summary>
    /// <remarks>
    /// Virtual as a test seam: an SD operation pays this twice (switch to the card, switch
    /// back), so a suite that exercises the command sequences pays it on every test while
    /// asserting nothing about it. A test double sets it to <see cref="TimeSpan.Zero"/>.
    /// </remarks>
    internal virtual TimeSpan SdInterfaceSettleDelay => TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// The step of the recheck schedule after the device reports no SD card (#896): the
    /// <c>n</c>th recheck waits <c>n</c> times this.
    /// </summary>
    /// <remarks>
    /// The firmware answers "is a card present?" from its last card-detect poll, which backs
    /// off to once every 5 s while no card is seen, and it starts a fresh poll as it answers
    /// rather than waiting for one. A negative answer can therefore be seconds out of date, and
    /// the firmware leaves it to the host to ask again. Virtual as a test seam, for the same
    /// reason as <see cref="SdInterfaceSettleDelay"/>.
    /// </remarks>
    internal virtual TimeSpan SdNoCardRecheckDelay => TimeSpan.FromSeconds(1);

    #endregion

    #region IWifiChipInfoProvider

    /// <inheritdoc />
    public Task<WifiChipInfo?> GetWifiChipInfoAsync(CancellationToken cancellationToken = default)
        => _wifiChipInfoOperations.GetWifiChipInfoAsync(cancellationToken);

    #endregion

    #region IDeviceDiagnostics

    /// <inheritdoc />
    public Task<IReadOnlyList<SystemLogEntry>> DrainSystemLogAsync(CancellationToken cancellationToken = default)
        => _diagnosticsOperations.DrainSystemLogAsync(cancellationToken);

    /// <inheritdoc />
    public Task ClearSystemLogAsync(CancellationToken cancellationToken = default)
        => _diagnosticsOperations.ClearSystemLogAsync(cancellationToken);

    /// <inheritdoc />
    public Task<LogLevelSetting> SetLogLevelAsync(string module, DeviceLogLevel level, CancellationToken cancellationToken = default)
        => _diagnosticsOperations.SetLogLevelAsync(module, level, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> GetCommandHistoryAsync(CancellationToken cancellationToken = default)
        => _diagnosticsOperations.GetCommandHistoryAsync(cancellationToken);

    /// <inheritdoc />
    public Task TestSystemLogAsync(CancellationToken cancellationToken = default)
        => _diagnosticsOperations.TestSystemLogAsync(cancellationToken);

    /// <inheritdoc />
    public Task<int> GetSystemErrorCountAsync(CancellationToken cancellationToken = default)
        => _diagnosticsOperations.GetSystemErrorCountAsync(cancellationToken);

    /// <inheritdoc />
    public Task<StreamStats> GetStreamStatsAsync(CancellationToken cancellationToken = default)
        => _diagnosticsOperations.GetStreamStatsAsync(cancellationToken);

    /// <inheritdoc />
    public Task<MemoryDiagnostics> GetMemoryDiagnosticsAsync(CancellationToken cancellationToken = default)
        => _diagnosticsOperations.GetMemoryDiagnosticsAsync(cancellationToken);

    #endregion

    #region Console keep-alive (issue #1105)

    /// <summary>
    /// The keep-alive interval a device on a <see cref="TcpStreamTransport"/> starts with.
    /// </summary>
    /// <remarks>
    /// The firmware closes a quiet TCP console after 300 s (measured on FW 3.9.x). A minute leaves
    /// room for four missed keep-alives, and costs one short query a minute on an idle link.
    /// </remarks>
    internal static readonly TimeSpan DefaultTcpConsoleKeepAliveInterval = TimeSpan.FromSeconds(60);

    /// <summary>How long a keep-alive waits for its answer.</summary>
    private static readonly TimeSpan ConsoleKeepAliveResponseTimeout = TimeSpan.FromSeconds(2);

    private readonly Lock _consoleKeepAliveGate = new();
    private ConsoleKeepAlive _consoleKeepAlive = null!;
    private TimeSpan _consoleKeepAliveInterval;
    private long _inboundFrameCount;

    /// <summary>
    /// Gets or sets how long the link must be quiet before the device sends a keep-alive query, so
    /// the firmware does not close the console for inactivity. <see cref="TimeSpan.Zero"/> turns
    /// the keep-alive off.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The firmware closes a TCP console that has received nothing for 300 s, and the OS TCP
    /// keep-alive does not reset that timer. While this is on, a link that Core has sent nothing
    /// on for this long gets a <c>SYSTem:ERRor:COUNt?</c>, which only reads the device's error
    /// count. Any command a caller sends resets the wait, so a busy link gets no keep-alives.
    /// </para>
    /// <para>
    /// The default is 60 seconds on a TCP (WiFi) transport and off on any other. A serial console
    /// has no idle timeout.
    /// </para>
    /// <para>
    /// The keep-alive runs under the same lock as <see cref="DaqifiDevice.RunExclusiveAsync(Func{CancellationToken, Task}, CancellationToken)"/>,
    /// so it never runs during a stream start, an SD card transfer, another text query or an
    /// exclusive block; one that falls due during any of these waits for it to end. None is sent
    /// while streaming (the stream keeps the console alive), while frames arrive, or while the
    /// device is being initialized. A keep-alive that gets no answer is logged; two in a row on a
    /// TCP transport, with nothing received from the device between them, mean the console is gone,
    /// and the session is reported as
    /// <see cref="DeviceState.Lost"/> the way a transport drop is, so <see cref="DaqifiDevice.ReconnectOptions"/>
    /// applies.
    /// </para>
    /// <para>
    /// Each session has its own keep-alive. It stops when the session ends, by
    /// <see cref="DaqifiDevice.Disconnect"/>, a drop or a dispose, and a reconnect starts a new
    /// one. A change takes effect at once on a session that is up.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when the value is negative, or longer than <see cref="int.MaxValue"/> milliseconds.
    /// </exception>
    public TimeSpan ConsoleKeepAliveInterval
    {
        get
        {
            lock (_consoleKeepAliveGate)
            {
                return _consoleKeepAliveInterval;
            }
        }

        set
        {
            if (value < TimeSpan.Zero || value.TotalMilliseconds > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    "The console keep-alive interval must be zero (off) or positive, and no longer than int.MaxValue milliseconds.");
            }

            lock (_consoleKeepAliveGate)
            {
                if (_consoleKeepAliveInterval == value)
                {
                    return;
                }

                _consoleKeepAliveInterval = value;

                // Restarted rather than left to pick the value up: the running loop may be part-way
                // through a wait sized by the old one.
                if (DeviceLifecycleTable.IsLive(State))
                {
                    _consoleKeepAlive.Start(value);
                }
            }
        }
    }

    /// <summary>The keep-alive itself, for tests.</summary>
    internal ConsoleKeepAlive ConsoleKeepAlive => _consoleKeepAlive;

    TimeProvider IConsoleKeepAliveHost.Clock => Clock;

    TimeProvider IWakeHost.Clock => Clock;

    async Task<int?> IWakeHost.AskNumberAsync(IOutboundMessage<string> question, CancellationToken cancellationToken) =>
        await WaitForEarlierRepliesAsync(StreamOwnerResponseTimeout, StreamOwnerResponseTimeout, cancellationToken).ConfigureAwait(false)
            ? await AskNumberOnceAsync(question, cancellationToken).ConfigureAwait(false)
            : null;

    ILogger IConsoleKeepAliveHost.Logger => DiagnosticsLogger;

    string IConsoleKeepAliveHost.Name => Name;

    long IConsoleKeepAliveHost.LastSendTimestamp => LastSendTimestamp;

    long IConsoleKeepAliveHost.InboundFrameCount => Volatile.Read(ref _inboundFrameCount);

    long IConsoleKeepAliveHost.InboundReadCount => InboundReadCount;

    /// <inheritdoc />
    /// <remarks>
    /// <see cref="DeviceState.Initializing"/> is left out: initialization runs its own exchanges,
    /// and a query of the keep-alive's between two of them is not what it expects.
    /// </remarks>
    bool IConsoleKeepAliveHost.KeepAliveAllowed =>
        (State is DeviceState.Connected or DeviceState.Ready or DeviceState.InitializationFailed)
        && !IsStreaming;

    Task IConsoleKeepAliveHost.RunExclusiveAsync(
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken) => RunExclusiveAsync(operation, cancellationToken);

    async Task<bool> IConsoleKeepAliveHost.SendKeepAliveQueryAsync(CancellationToken cancellationToken)
    {
        var lines = await ExecuteTextCommandAsync(
            () =>
            {
                // Looked at once more right before the write: the session this keep-alive belongs
                // to cancels it as it ends, and nothing of it may reach the session after it.
                cancellationToken.ThrowIfCancellationRequested();
                Send(ScpiMessageProducer.GetSystemErrorCount);
            },
            responseTimeout: ConsoleKeepAliveResponseTimeout,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return lines.Count > 0;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Handed to the transport rather than applied to the device's state here, so the loss takes the
    /// path every other detected drop takes: once per connection, never applied to a connection
    /// that replaced it, the socket closed, then <see cref="DeviceState.Lost"/> and the reconnect
    /// policy. Only a TCP transport has a console that times out; on any other this does nothing.
    /// </remarks>
    void IConsoleKeepAliveHost.ReportUnresponsive(int missedReplies, object session)
    {
        if (Transport is TcpStreamTransport tcp)
        {
            tcp.ReportUnresponsive($"the device did not answer {missedReplies} console keep-alives in a row", session);
        }
    }

    /// <inheritdoc />
    object? IConsoleKeepAliveHost.KeepAliveSession => (Transport as TcpStreamTransport)?.DropDetectionSession;

    #endregion

    #region Stalled stream (issue #1207)

    private StreamStallWatch _stallWatch = null!;

    /// <summary>The watch itself, for tests.</summary>
    internal StreamStallWatch StallWatch => _stallWatch;

    TimeProvider IStreamStallHost.Clock => Clock;

    long IStreamStallHost.InboundFrameCount => Volatile.Read(ref _inboundFrameCount);

    bool IStreamStallHost.IsRunning(StreamingSession session) => _session.IsRunning(session);

    void IStreamStallHost.RaiseStreamStalled(TimeSpan silentTime) =>
        EventRaiser.Raise(
            StreamStalled, this, new StreamSilenceEventArgs(silentTime), nameof(StreamStalled), TraceSubscriberError);

    void IStreamStallHost.RaiseStreamResumed(TimeSpan silentTime) =>
        EventRaiser.Raise(
            StreamResumed, this, new StreamSilenceEventArgs(silentTime), nameof(StreamResumed), TraceSubscriberError);

    #endregion

    #region IDeviceOperationHost / ISdCardOperationHost

    // Explicit implementation: this is how the collaborators reach the device, and none of it
    // belongs on the public surface. Every member forwards to the member it names, so the
    // virtual ones stay virtual and a subclass that overrides them still intercepts every
    // operation that was moved out of this class.

    bool IDeviceOperationHost.IsConnected => IsConnected;

    bool IDeviceOperationHost.IsStreaming => IsStreaming;

    bool IDeviceOperationHost.IsAcquiringOnDevice => _session.IsAcquiringOnDevice;

    bool IDeviceOperationHost.SendStreamStop() => _session.SendStreamStop();

    int IDeviceOperationHost.SampleRateHz => SampleRateHz;

    void IDeviceOperationHost.StopStreaming() => StopStreaming();

    void IDeviceOperationHost.StartStreaming() => StartStreaming();

    void IDeviceOperationHost.Send<T>(IOutboundMessage<T> message) => Send(message);

    void IDeviceOperationHost.ReportHeldBackCommandRefused(Exception refusal) =>
        RaiseDeviceError(DeviceErrorSource.Unknown, refusal);

    bool IDeviceOperationHost.HasDeferredSends => HasDeferredSends;

    bool IDeviceOperationHost.SendsAreNeverHeldBack => SendsAreNeverHeldBack;

    DeviceMetadata IDeviceOperationHost.Metadata => Metadata;

    void IDeviceOperationHost.UpdateMetadata(Func<DeviceMetadata, DeviceMetadata> change) =>
        UpdateMetadata(change);

    void IDeviceOperationHost.Disconnect() => Disconnect();

    IReadOnlyList<IChannel> IDeviceOperationHost.SnapshotChannels() => SnapshotChannels();

    /// <inheritdoc />
    long IDeviceOperationHost.ChannelStateVersion => ChannelStateVersion;

    void IDeviceOperationHost.WithChannelsLock(Action action) => WithChannelsLock(action);

    Task<IReadOnlyList<string>> IDeviceOperationHost.ExecuteTextCommandAsync(
        Action setupAction,
        TimeSpan? responseTimeout,
        TimeSpan? completionTimeout,
        Func<CancellationToken, Task>? prepareAsync,
        Func<Task>? finalizeAsync,
        bool keepBlankLines,
        CancellationToken cancellationToken)
        => ExecuteTextCommandAsync(
            setupAction, responseTimeout, completionTimeout, prepareAsync, finalizeAsync,
            keepBlankLines, cancellationToken);

    Task<IReadOnlyList<string>> IDeviceOperationHost.DrainErrorQueueAsync(
        int maximumIterations,
        CancellationToken cancellationToken)
        => DrainErrorQueueAsync(maximumIterations, cancellationToken);

    async Task<bool> IDeviceOperationHost.DrainErrorQueueToEmptyAsync(
        int maximumIterations,
        CancellationToken cancellationToken)
    {
        var drain = await DrainErrorQueueUntilEmptyAsync(maximumIterations, firstResponseTimeout: null, cancellationToken)
            .ConfigureAwait(false);
        return drain.ReachedEmpty;
    }

    Task IDeviceOperationHost.ExecuteRawCaptureAsync(
        Func<Stream, CancellationToken, Task> rawAction,
        CancellationToken cancellationToken)
        => ExecuteRawCaptureAsync(rawAction, cancellationToken);

    bool IDeviceOperationHost.Supports(DeviceFeature feature) => Supports(feature);

    void IDeviceOperationHost.EnsureSupported(DeviceFeature feature) => EnsureSupported(feature);

    FeatureNotSupportedException IDeviceOperationHost.CreateFeatureNotSupportedException(DeviceFeature feature, IReadOnlyList<string> rawDeviceResponse)
        => CreateFeatureNotSupportedException(feature, rawDeviceResponse);

    bool ISdCardOperationHost.IsUsbConnection => IsUsbConnection;

    bool ISdCardOperationHost.AsyncReadsIgnoreCancellation => AsyncReadsIgnoreCancellation;

    bool ISdCardOperationHost.IsLoggingToSdCard => IsLoggingToSdCard;

    void ISdCardOperationHost.StartSdCardLogStream(int rateHz) => _session.StartSdCardLogStream(rateHz);

    void ISdCardOperationHost.SendEnabledAnalogChannels() => _channelControl.SendEnabledAnalogChannels();

    async Task ISdCardOperationHost.LowerInheritedStreamingFrequencyAsync(CancellationToken cancellationToken)
    {
        // Not while a stream is running: a text exchange would misframe its frames, and its rate
        // is one the device is already streaming at.
        if (!_session.IsFrequencyInherited || IsStreaming)
        {
            return;
        }

        // A cap that cannot be read lowers the rate to Core's default rather than sending a rate
        // nothing has shown the card can take.
        _session.LowerInheritedFrequency(
            await ReadCurrentMaximumStreamingRateAsync(cancellationToken).ConfigureAwait(false));
    }

    Task<DeviceStreamOwner> ISdCardOperationHost.AskStreamOwnerAsync(CancellationToken cancellationToken)
        => AskStreamOwnerAsync(cancellationToken);

    Task<DeviceStreamOwner> IAdcCalibrationBackupHost.AskStreamOwnerAsync(CancellationToken cancellationToken)
        => AskStreamOwnerAsync(cancellationToken);

    async Task<SdCardLogFate> ISdCardOperationHost.AskWhatBecameOfTheLogAsync(CancellationToken cancellationToken)
    {
        if (!IsLoggingToSdCard || Transport == null || !IsConnected || SendsAreHeldBack)
        {
            return SdCardLogFate.Unknown;
        }

        return await AskAheadOfStopAsync(cancellationToken).ConfigureAwait(false) switch
        {
            { Owner: DeviceStreamOwner.OtherClient or DeviceStreamOwner.SdCard } => SdCardLogFate.TakenOver,
            { Owner: DeviceStreamOwner.None } or { Destination: StreamInterface.Usb or StreamInterface.Wifi } => SdCardLogFate.Ended,
            _ => SdCardLogFate.Unknown,
        };
    }

    async Task<string?> ISdCardOperationHost.AskBoardSerialNumberAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<string> lines;
        using (EndExchangesOn(FinalReply.Identification))
        {
            lines = await ExecuteTextCommandAsync(
                () => Send(ScpiMessageProducer.GetDeviceIdentity),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var serialNumber = lines.Select(IdentificationReply.TryRead).FirstOrDefault(reply => reply != null)?.DeviceSn;

        // In the form in which a status reports it: DeviceMetadata does the same.
        return serialNumber is > 0
            ? serialNumber.Value.ToString()
            : lines.Any(IdentificationReply.SaysNoSerial) ? string.Empty : null;
    }

    // A log sends no samples to this machine. Those of a live stream before it are read or discarded
    // before the log starts, and the count begins again with each session.
    bool ISdCardOperationHost.SamplesCameDuringTheLog =>
        IsLoggingToSdCard && _frameDecoder.AdmittedStreamFrameCount > 0;

    void ISdCardOperationHost.EndSdCardLogWithoutStop()
    {
        if (_session.Current is { Kind: StreamingSessionKind.SdCardLog } log)
        {
            _session.TryMarkStartRefused(log);
        }

        SafeTrace(() => $"[{nameof(StopSdCardLoggingAsync)}] Sent no stop: the device streams for another client.");
    }

    /// <inheritdoc cref="SdCardOperations.LastLogWasTakenOver"/>
    internal virtual bool LastSdCardLogWasTakenOver => _sdCardOperations.LastLogWasTakenOver;

    TimeSpan ISdCardOperationHost.SdCardDownloadTimeout => SdCardDownloadTimeout;

    TimeSpan ISdCardOperationHost.SdCardTransferIdleTimeout => SdCardTransferIdleTimeout;

    TimeSpan ISdCardOperationHost.SdInterfaceSettleDelay => SdInterfaceSettleDelay;

    TimeSpan ISdCardOperationHost.SdNoCardRecheckDelay => SdNoCardRecheckDelay;

    Task<IReadOnlyList<string>> ISdCardOperationHost.TurnDeviceEchoOffAsync(
        CancellationToken cancellationToken,
        Action? beforeEachSend)
        => TurnDeviceEchoOffAsync(cancellationToken, beforeEachSend);

    /// <inheritdoc cref="ISdCardOperationHost.TurnDeviceEchoOffAsync"/>
    /// <remarks>
    /// One text exchange: the echo-off command, then the echo query, whose answer ends the
    /// exchange promptly. With echo on, the echo of the first command arrives in the same
    /// exchange and is dropped with it; the query itself is no longer echoed.
    /// </remarks>
    internal virtual Task<IReadOnlyList<string>> TurnDeviceEchoOffAsync(
        CancellationToken cancellationToken,
        Action? beforeEachSend = null)
        => ExecuteTextCommandAsync(
            () =>
            {
                beforeEachSend?.Invoke();
                Send(ScpiMessageProducer.DisableDeviceEcho);
                beforeEachSend?.Invoke();
                Send(ScpiMessageProducer.GetDeviceEcho);
            },
            completionTimeout: EchoOffCompletionTimeout,
            cancellationToken: cancellationToken);

    /// <summary>
    /// How long the device must be quiet after the echo query's answer before the exchange that
    /// turns echo off ends. The answer is one short line, so this only covers a trailing prompt.
    /// </summary>
    private static readonly TimeSpan EchoOffCompletionTimeout = TimeSpan.FromMilliseconds(100);

    /// <inheritdoc />
    TimeProvider ISdCardOperationHost.TimeProvider => Clock;

    void ISdCardOperationHost.RaiseLowSdSpaceWarning(LowSdSpaceWarningEventArgs e) => OnLowSdSpaceWarning(e);

    Task<ErrorQueueDrainResult> ISdCardOperationHost.DrainErrorQueueUntilEmptyAsync(
        int maximumIterations,
        TimeSpan? firstResponseTimeout,
        CancellationToken cancellationToken,
        Action? beforeEachQuery)
        => DrainErrorQueueUntilEmptyAsync(maximumIterations, firstResponseTimeout, cancellationToken, beforeEachQuery);

    bool ISdCardOperationHost.IsDisconnecting => State == DeviceState.Disconnecting;

    async Task ISdCardOperationHost.CloseUnusableLinkAsync(string reason)
    {
        try
        {
            // The transport reports this as it does a drop, which ends the session, makes the device
            // Lost and starts an automatic reconnect if there is one.
            if (Transport is { } transport)
            {
                await transport.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            // After the close: a handler can connect again, and that connection must stay.
            RaiseDeviceError(DeviceErrorSource.MessageConsumer, new IOException(reason));
        }
    }

    Task ISdCardOperationHost.RunAbandonableExclusiveAsync(
        Func<CancellationToken, Task> operation,
        CancellationToken abandonedSignal,
        CancellationToken cancellationToken)
        => RunAbandonableExclusiveAsync(operation, abandonedSignal, cancellationToken);

    void IDeviceOperationHost.RaiseStreamFrameDiscarded(StreamFrameDiscardedEventArgs e)
        => RaiseStreamFrameDiscarded(e);

    void IDeviceOperationHost.RaiseGapDetected(TimestampGapEventArgs e) => RaiseGapDetected(e);

    bool IDeviceOperationHost.HasStreamFrameDecodedSubscribers => StreamFrameDecoded != null;

    void IDeviceOperationHost.RaiseStreamFrameDecoded(StreamFrameDecodedEventArgs e) => RaiseStreamFrameDecoded(e);

    void IDeviceOperationHost.RaiseChannelStateChanged(ChannelStateChangedEventArgs e) => RaiseChannelStateChanged(e);

    // Deliberately base.OnStreamMessageReceived and not the override: the override is what hands
    // the frame to the decoder in the first place, so calling it here would recurse. This is the
    // same base call the decode block made before it moved out.
    void IDeviceOperationHost.RaiseRawStreamFrame(DaqifiOutMessage message)
        => base.OnStreamMessageReceived(message);

    Action? IDeviceOperationHost.PrepareStreamDecodeFailure(Exception error)
        => PrepareDeviceError(DeviceErrorSource.StreamDecode, error);

    #endregion

    #region IStreamingSessionHost

    // The seam the streaming-session controller reaches the device through. Same arrangement as
    // the block above and for the same reason: every member forwards to the member it names, so
    // a subclass override of Send{T} still intercepts every command the session issues.

    void IStreamingSessionHost.EnsureConnected() => EnsureConnected();

    void IStreamingSessionHost.EnsureMessageReaderRunning() => EnsureMessageReaderRunning(nameof(StartStreaming));

    bool IStreamingSessionHost.PreserveActiveStream => PreserveActiveStream;

    bool IStreamingSessionHost.IsUsbConnection => IsUsbConnection;

    bool IStreamingSessionHost.RefusesSettingsDuringStream => RefusesSettingsDuringStream;

    private bool RefusesSettingsDuringStream =>
        FirmwareVersion.TryParse(Metadata.FirmwareVersion, out var firmware)
        && firmware >= DeviceFeatureRequirements.SettingsRefusedDuringStreamMinFirmware;

    void IStreamingSessionHost.Send<T>(IOutboundMessage<T> message) => Send(message);

    void IStreamingSessionHost.SendNow<T>(IOutboundMessage<T> message) =>
        ((IOperationSerializationHost)this).SendNow(message);

    bool IStreamingSessionHost.ReaderRunsForHeldBackStart(Action<Exception> onNotSent) =>
        ReaderRunsForHeldBackSend(nameof(StartStreaming), onNotSent);

    bool IStreamingSessionHost.SendsAreNeverHeldBack => SendsAreNeverHeldBack;

    bool IStreamingSessionHost.SendsAreHeldBack => SendsAreHeldBack;

    int IStreamingSessionHost.MaximumSampleRateHz => Metadata.Capabilities.MaximumSampleRateHz;

    // A start that is held back goes out behind the enables that are.
    int IStreamingSessionHost.CurrentMaximumSampleRateHz => SampleRateCap.ComputeForDevice(this, _channelControl.IsEnabledAheadOfNextSend);

    bool IStreamingSessionHost.IsEnableRequested(IChannel channel) => _channelControl.IsEnableRequested(channel);

    // TimestampFrequencyHz is supplied here rather than exposed on the seam: it is the device's
    // own report of its tick rate, read at exactly the moment the old BeginStreamingSession
    // read it.
    void IStreamingSessionHost.BeginDecoderSession(int streamingFrequencyHz)
        => _frameDecoder.BeginSession(TimestampFrequencyHz, streamingFrequencyHz);

    void IStreamingSessionHost.NoteStreamOut(StreamingSession session, int rateHz) => _stallWatch.Watch(session, rateHz);

    TimeProvider IStreamingSessionHost.Clock => Clock;

    void IStreamingSessionHost.EndSdCardLogSession() => _sdCardOperations.EndLoggingSession();

    ITrackedSend IStreamingSessionHost.TrackAdcEnableMask(uint mask) => _channelControl.RawAdcMask(mask);

    void IStreamingSessionHost.SendEnabledChannelsNow() =>
        _channelControl.SendEnabledChannelsNow(((IOperationSerializationHost)this).SendNow, RefusesSettingsDuringStream);

    IReadOnlyList<IChannel> IStreamingSessionHost.SnapshotChannels() => GetChannelsSnapshot();

    void IStreamingSessionHost.DisableAllChannels() => DisableAllChannels();

    void IStreamingSessionHost.EnableChannels(IEnumerable<IChannel> channels) => EnableChannels(channels);

    #endregion
}
