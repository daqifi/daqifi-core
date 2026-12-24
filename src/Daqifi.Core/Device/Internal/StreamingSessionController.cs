using System;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Channel;
using Daqifi.Core.Communication;
using Daqifi.Core.Device.Capabilities;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.SdCard;
using static Daqifi.Core.Internal.DiagnosticGuard;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// The session a streaming device is in. There is one acquisition on the device, so there is one
/// value: it is what <see cref="DaqifiStreamingDevice.IsStreaming"/> and
/// <see cref="DaqifiStreamingDevice.IsLoggingToSdCard"/> are both read from, which is what stops
/// them disagreeing (issue #932).
/// </summary>
internal enum StreamingSessionKind
{
    /// <summary>Nothing is running.</summary>
    None,

    /// <summary>The stream is running and its data comes to this machine.</summary>
    LiveStream,

    /// <summary>The stream is running and its data goes to the SD card.</summary>
    SdCardLog,
}

/// <summary>
/// One session of a streaming device, or the idle time between two. Compared by reference.
/// </summary>
internal sealed class StreamingSession(StreamingSessionKind kind)
{
    /// <summary>What kind of session it is.</summary>
    internal StreamingSessionKind Kind { get; } = kind;

    /// <summary>
    /// Why this session's start was dropped instead of sent, or <c>null</c>. Written on the thread
    /// that replays a parked start, read on the one that is confirming it.
    /// </summary>
    internal Exception? StartNotSent
    {
        get => Volatile.Read(ref _startNotSent);
        set => Volatile.Write(ref _startNotSent, value);
    }

    private Exception? _startNotSent;
}

/// <summary>
/// Owns what a streaming device knows about the streaming session it is in: whether one is
/// running and of which kind, the rate it runs at, how a session begins and ends, how a session
/// driven by raw commands is kept in step, and what is restored after an automatic reconnect.
/// </summary>
/// <remarks>
/// <para>
/// These were four separate concerns scattered through <see cref="DaqifiStreamingDevice"/> —
/// the <c>IsStreaming</c>/<c>SampleRateHz</c> pair, the start/stop pair, the
/// <c>Send</c>-tracking region for issue #379, and the reconnect snapshot region — but they are
/// one piece of state and one set of rules about moving it. Splitting the session flag from the
/// code that decides when a session begins is exactly how the two drift, and the tracking
/// region's own documentation says as much: a raw-started stream that skipped
/// <see cref="BeginStreamingSession"/> would decode frames against the previous session's
/// timestamp anchor, silently.
/// </para>
/// <para>
/// The device keeps every public member; each one forwards here. Extracted as part of #344.
/// </para>
/// </remarks>
internal sealed class StreamingSessionController
{
    private readonly IStreamingSessionHost _host;

    internal StreamingSessionController(IStreamingSessionHost host)
    {
        _host = host;
    }

    /// <summary>
    /// What is recorded, and what the device is doing, as one value.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The two are the same except while a start or a stop is held back behind an operation on
    /// another flow: that is recorded when it is sent, because its caller goes on from there, and
    /// reaches the device later or not at all. Everything the holding back brings up is answered
    /// from this one value. A start whose session is recorded but not on the device has not gone
    /// out. A command that will not be sent takes the record back to what the device is doing. And a
    /// start recorded behind a stop goes out behind one, if the device is still streaming.
    /// </para>
    /// <para>
    /// Only the session is recorded ahead like that. The rest of what a start or a stop changes (the
    /// rate, the decoder, when the last stop went out) changes when it goes out; see
    /// <see cref="StartOrStop"/>.
    /// </para>
    /// <para>
    /// Replaced whole, so a teardown can end a session without waiting for anybody's send.
    /// </para>
    /// </remarks>
    /// <param name="Recorded">
    /// The session this device is in. Every session that begins or ends is a new object, so a caller
    /// that holds one can tell whether what it is asking about is still what is running, and change
    /// the state only if it is.
    /// </param>
    /// <param name="OnDevice">The session of the last start or stop that went out.</param>
    /// <param name="Epoch">
    /// Moves on whenever something takes effect without having been held back. Whatever is held back
    /// from an earlier epoch has been overtaken, and is dropped when its turn comes: the operation it
    /// waits for sent something newer.
    /// </param>
    /// <param name="Last">The command that was recorded last, while it is held back.</param>
    private sealed record State(StreamingSession Recorded, StreamingSession OnDevice, long Epoch, StartOrStop? Last)
    {
        /// <summary>This state once <paramref name="session"/> is both recorded and on the device.</summary>
        internal State Settled(StreamingSession session) => new(session, session, Epoch + 1, null);
    }

    private State _state = CreateIdleState();

    private static State CreateIdleState()
    {
        var idle = new StreamingSession(StreamingSessionKind.None);
        return new State(idle, idle, 0, null);
    }

    /// <summary>
    /// Replaces the state with what <paramref name="change"/> makes of it, or leaves it when that is
    /// <c>null</c>.
    /// </summary>
    private bool TryChange(Func<State, State?> change)
    {
        while (true)
        {
            var seen = Volatile.Read(ref _state);
            if (change(seen) is not { } next)
            {
                return false;
            }

            if (ReferenceEquals(Interlocked.CompareExchange(ref _state, next, seen), seen))
            {
                return true;
            }
        }
    }

    /// <summary>The session this device is in; see <see cref="State"/>.</summary>
    internal StreamingSession Current => Volatile.Read(ref _state).Recorded;

    /// <summary>
    /// Whether the start of <paramref name="session"/> has yet to go out. Whatever the device sends
    /// until then belongs to the stream before it.
    /// </summary>
    internal bool IsStartHeldBack(StreamingSession session)
    {
        var state = Volatile.Read(ref _state);
        return ReferenceEquals(state.Recorded, session) && !ReferenceEquals(state.OnDevice, session);
    }

    /// <summary>
    /// Makes each start and each stop one step: what is recorded, the decoder's reset, and the
    /// command going out.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two callers that interleave inside those steps leave the device doing one thing and
    /// <see cref="IsStreaming"/> saying another (a stop overtaking the start it was meant to stop),
    /// or reset the decoder under a stream that is delivering (a start that loses to another one).
    /// A caller that loses waits here for the winner and then sees a session that is running or
    /// stopped, never one half-way.
    /// </para>
    /// <para>
    /// Nothing that changes the state without sending anything takes it, except
    /// <see cref="TryMarkStopNotTaken"/>, which lets a session begin. So a teardown never waits for
    /// a send, and a start that finds the state replaced begins again. Taken before the channels
    /// lock, never inside it, and never held across an await. It is reentrant, because a typed start
    /// or stop sends through <see cref="SendTracked"/>.
    /// </para>
    /// </remarks>
    private readonly Lock _transitions = new();

    /// <summary>
    /// The typed start or stop that is being sent, for the <see cref="SendTracked"/> underneath it.
    /// Guarded by <see cref="_transitions"/>.
    /// </summary>
    private TypedSend? _typedSend;

    /// <param name="Before">The state it was sent in.</param>
    /// <param name="Session">The session it records.</param>
    /// <param name="Rate">The rate of a start.</param>
    /// <param name="DecoderBegun">Whether the decoder has been set up for a start already.</param>
    private sealed record TypedSend(State Before, StreamingSession Session, StartRate Rate, bool DecoderBegun);

    /// <summary>
    /// Records <paramref name="session"/> and then sends the command for it: recorded first, so that
    /// a connection that ends meanwhile ends the session. A command that cannot be sent leaves the
    /// state as it was. Runs under <see cref="_transitions"/>.
    /// </summary>
    /// <returns><c>false</c>, with nothing sent, when the connection ended first.</returns>
    private bool TryRecordAndSend(
        State before, StreamingSession session, IOutboundMessage<string> command, StartRate rate = default)
    {
        // Before the session is recorded, because the frames that arrive from there on are decoded.
        // Not while it waits for another operation: what arrives then is the stream before it, and
        // the decoder is set up when the start goes out.
        var begins = before.Recorded.Kind == StreamingSessionKind.None;
        var beginDecoder = session.Kind != StreamingSessionKind.None
            && (begins || IsStartHeldBack(before.Recorded))
            && before.OnDevice.Kind == StreamingSessionKind.None
            && !_host.SendsAreHeldBack;
        if (beginDecoder)
        {
            BeginStreamingSession(rate.Hz);
        }

        if (!TryChange(state => ReferenceEquals(state, before) ? before.Settled(session) : null))
        {
            return false;
        }

        _typedSend = new TypedSend(before, session, rate, beginDecoder);
        bool tracked;
        try
        {
            _host.Send(command);
        }
        catch
        {
            TryChange(state => ReferenceEquals(state.Recorded, session) ? before with { Epoch = state.Epoch } : null);
            throw;
        }
        finally
        {
            tracked = _typedSend == null;
            _typedSend = null;
        }

        if (!tracked)
        {
            // An override sent it some other way.
            NoteOut(session, rate);
        }

        return true;
    }

    /// <summary>
    /// The interface of the last <c>SYSTem:STReam:INTerface</c> that went out on this connection,
    /// which is where the caller wants a live stream to go.
    /// </summary>
    private volatile StreamInterface _liveStreamInterface = StreamInterface.Usb;

    /// <summary>
    /// Whether <see cref="_liveStreamInterface"/> includes the SD card, so that a live stream writes
    /// the card because the caller wants it to.
    /// </summary>
    internal bool CardSelectedForLiveStream => _liveStreamInterface is StreamInterface.SdCard or StreamInterface.All;

    /// <summary>Whether a live stream goes to the link of this connection, because the caller selected nothing else.</summary>
    internal bool LiveStreamGoesToThisLink => _liveStreamInterface == StreamInterface.Usb;

    /// <summary>
    /// Sets what Core reads the frames of a live stream by, ahead of its start.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The device has one channel set, one stream format and one stream interface for all its
    /// clients. A second client can have changed them, and nothing tells this one. A frame has the
    /// values and not the channel numbers, so with another set the values would go to the wrong
    /// channels.
    /// </para>
    /// <para>
    /// No stop goes out first: it would end the stream or the SD log of another client. The device
    /// refuses the channels during one, but firmware before 3.9.0 takes the rest and would change
    /// the file that is being written. So the rest goes only to firmware that refuses it too
    /// (<see cref="IStreamingSessionHost.RefusesSettingsDuringStream"/>).
    /// </para>
    /// <para>
    /// A caller that selected the card has set the format and the interface up for it, so those stay.
    /// An observing connection changes nothing.
    /// </para>
    /// </remarks>
    private void SetUpLiveStream()
    {
        if (!_host.PreserveActiveStream)
        {
            if (!CardSelectedForLiveStream && _host.RefusesSettingsDuringStream)
            {
                _host.SendNow(ScpiMessageProducer.SetProtobufStreamFormat);
            }

            _host.SendEnabledChannelsNow();
        }

        SwitchSdLoggingOffForLiveStream();
    }

    /// <summary>
    /// Switches SD logging off ahead of a live stream that is not meant for the card.
    /// </summary>
    /// <remarks>
    /// <para>
    /// While <c>SYSTem:STORage:SD:ENAble</c> is 1, the firmware writes every stream that is not a
    /// WiFi one to the card too, whatever interface is selected. The file it writes is the one that
    /// <c>SD:FILE</c> names, which is the last recording: before 3.10.0 the firmware empties it first,
    /// and from 3.10.0 on it refuses the start with <c>-200</c> while that file exists. A stream that
    /// is a WiFi one never goes to the card, but from 3.10.0 on the firmware refuses its start with
    /// <c>-221</c> in that state (#1238).
    /// </para>
    /// <para>
    /// A crash, another program or a download that did not finish leaves the board like that, so
    /// Core cannot know, and says so each time.
    /// </para>
    /// <para>
    /// The firmware refuses it while the card is busy. Over USB the start that follows could then
    /// still write the card, so nothing is sent while that is possible (<see cref="SdCardDoubt"/>).
    /// A WiFi stream cannot do that: its start is refused too, or it streams and leaves the card alone.
    /// So Core does not ask there first, which would cost an exchange on each connection.
    /// </para>
    /// <para>
    /// A start sent over WiFi is a WiFi stream unless an interface that includes the card was left
    /// selected. So interface 0 goes out first: with it, a start streams to the link it came from, and
    /// the firmware takes it while the card is busy too. Interface 1 would do the same for this start,
    /// but from 3.10.0 on the board keeps it as the user's choice, and sends a later USB stream to
    /// WiFi. A USB connection selects its interface when it is initialized, and from firmware 3.9.0 on
    /// again here, because a second client can have changed it since. That is the one its caller
    /// selected, if it did.
    /// </para>
    /// <para>
    /// Not sent after the caller selected the card too
    /// (<see cref="StreamInterface.All"/>), because the firmware would take that back.
    /// </para>
    /// </remarks>
    private void SwitchSdLoggingOffForLiveStream()
    {
        if (!CardSelectedForLiveStream)
        {
            if (!_host.IsUsbConnection)
            {
                _host.SendNow(ScpiMessageProducer.SetStreamInterface(StreamInterface.Usb));
            }
            else if (!_host.PreserveActiveStream && _host.RefusesSettingsDuringStream)
            {
                _host.SendNow(ScpiMessageProducer.SetStreamInterface(_liveStreamInterface));
            }

            _host.SendNow(ScpiMessageProducer.DisableStorageSd);
        }
    }

    /// <summary>
    /// Set while the device may be busy with its card for all Core knows, which is until it has
    /// answered that SD logging is off: from the beginning of a connection, because an earlier
    /// session can have left a file on its way. Each doubt is an object of its own, so that an
    /// answer ends the one it was asked for and not one of a connection that came up since.
    /// </summary>
    private object? _sdCardDoubt = new();

    /// <summary>
    /// What stands in the way of a live stream to USB only, or <c>null</c> when nothing does.
    /// </summary>
    internal object? SdCardDoubt =>
        _host.IsUsbConnection && !CardSelectedForLiveStream ? Volatile.Read(ref _sdCardDoubt) : null;

    /// <summary>
    /// Whether the device has to be asked about its card, and can be: its answer would be lost among
    /// the samples of a stream. For a caller that holds the device, so that no start goes out next.
    /// </summary>
    /// <remarks>
    /// Waits for a start that is being sent, because one that is refused is recorded as running
    /// until it has been taken back.
    /// </remarks>
    internal bool CanSettleSdCardDoubt()
    {
        lock (_transitions)
        {
            return SdCardDoubt != null && !IsAcquiringOnDevice;
        }
    }

    /// <summary>The device may be busy with its card from here on.</summary>
    private void BeginSdCardDoubt() => Volatile.Write(ref _sdCardDoubt, new object());

    /// <summary>The device has answered that SD logging is off.</summary>
    /// <param name="doubt">The <see cref="SdCardDoubt"/> it was asked because of.</param>
    internal void EndSdCardDoubt(object doubt) => Interlocked.CompareExchange(ref _sdCardDoubt, null, doubt);

    /// <summary>Refuses a live start that could be written over the last recording.</summary>
    private void ThrowIfSdCardInDoubt(bool startWasHeldBack)
    {
        if (SdCardDoubt == null)
        {
            return;
        }

        var refusal = new SdCardBusyException(
            "The stream was not started, because the device may still be busy with its SD card, and the stream could "
            + "replace the last recording on it. Wait a moment and start again.");
        _host.ReportSdCardInDoubt(refusal, startWasHeldBack);
        throw refusal;
    }

    /// <summary>What a start or a stop changes besides the session, once it has gone out.</summary>
    private void NoteOut(StreamingSession session, StartRate rate)
    {
        if (session.Kind == StreamingSessionKind.SdCardLog)
        {
            // Core selected the card for this log. That is not the caller asking for it on a later
            // live stream, which would write over the log.
            _liveStreamInterface = StreamInterface.Usb;
        }

        if (session.Kind == StreamingSessionKind.None)
        {
            NoteStopSent();
        }
        else
        {
            CommitRate(rate);
            _host.NoteStreamOut(session, rate.Hz);
        }
    }

    /// <summary>Whether <paramref name="session"/> is both recorded and what the device is doing.</summary>
    internal bool IsRunning(StreamingSession session)
    {
        var state = Volatile.Read(ref _state);
        return ReferenceEquals(state.Recorded, session) && ReferenceEquals(state.OnDevice, session);
    }

    /// <summary>
    /// Sends a stop that is held back, when what this flow sends next would go out ahead of it: only
    /// the flow whose operation it is held back behind can do that. Runs under
    /// <see cref="_transitions"/>.
    /// </summary>
    private void SendHeldBackStop()
    {
        var state = Volatile.Read(ref _state);
        if (_host.SendsAreNeverHeldBack
            && state.OnDevice.Kind != StreamingSessionKind.None
            && !ReferenceEquals(state.OnDevice, state.Recorded))
        {
            SendStreamStop();
        }
    }

    /// <summary>
    /// Whether a live stream has to be started for this flow to have one: none is recorded, or the
    /// one that is recorded waits for this flow's own operation to end.
    /// </summary>
    private bool NeedsStart(StreamingSession session) =>
        session.Kind == StreamingSessionKind.None
        || (session.Kind == StreamingSessionKind.LiveStream && _host.SendsAreNeverHeldBack && IsStartHeldBack(session));

    /// <inheritdoc cref="DaqifiStreamingDevice.IsStreaming"/>
    /// <remarks>
    /// Read-only: the session changes only through the methods of this class, each of which
    /// names why it changes (issue #940).
    /// </remarks>
    internal bool IsStreaming => Current.Kind != StreamingSessionKind.None;

    /// <summary>
    /// Whether the device is acquiring as of the last start or stop that went out, in the order
    /// commands reach it. Differs from <see cref="IsStreaming"/> while a start or stop is held
    /// back behind another operation, or has overtaken a command that was.
    /// </summary>
    internal bool IsAcquiringOnDevice => Volatile.Read(ref _state).OnDevice.Kind != StreamingSessionKind.None;

    /// <inheritdoc cref="DaqifiStreamingDevice.IsLoggingToSdCard"/>
    internal bool IsLoggingToSdCard => Current.Kind == StreamingSessionKind.SdCardLog;

    /// <summary>
    /// Sends the start of an SD card log and records that the stream now running is going to the
    /// card.
    /// </summary>
    /// <exception cref="DeviceNotConnectedException">The connection ended while the start was going out.</exception>
    internal void StartSdCardLogStream(int rateHz)
    {
        var session = new StreamingSession(StreamingSessionKind.SdCardLog);

        lock (_transitions)
        {
            SendHeldBackStop();

            if (TryRecordAndSend(
                    Volatile.Read(ref _state),
                    session,
                    ScpiMessageProducer.StartStreaming(rateHz),
                    RateOfAStartAt(rateHz))
                && ReferenceEquals(Current, session))
            {
                return;
            }
        }

        throw new DeviceNotConnectedException(
            "The connection ended while the SD card log was starting, so whether the device is logging is unknown.");
    }

    /// <summary>
    /// Sends a stop whatever is recorded, and ends the session of either kind.
    /// </summary>
    /// <remarks>
    /// What the SD operations send defensively before they touch the card (issue #118). A stop that
    /// cannot be sent leaves the session as it was.
    /// </remarks>
    /// <returns>Whether a session was running.</returns>
    internal bool SendStreamStop()
    {
        lock (_transitions)
        {
            while (true)
            {
                var before = Volatile.Read(ref _state);
                if (TryRecordAndSend(
                        before, new StreamingSession(StreamingSessionKind.None), ScpiMessageProducer.StopStreaming))
                {
                    return before.Recorded.Kind != StreamingSessionKind.None;
                }
            }
        }
    }

    /// <summary>Records when a stop went out, for <see cref="RemainingSettleTime"/>.</summary>
    private void NoteStopSent() => Volatile.Write(ref _stopSent, new StopSent(_host.Clock.GetTimestamp()));

    /// <summary>When a stop was last sent, or <c>null</c> when none has been.</summary>
    private StopSent? _stopSent;

    /// <summary>The last stop that went out, as an identity.</summary>
    internal object? LastStopSent => Volatile.Read(ref _stopSent);

    /// <summary>A reference, so that it is published whole.</summary>
    private sealed record StopSent(long Timestamp);

    /// <summary>
    /// How much longer frames of a stopped stream may still be arriving, given that they take up
    /// to <paramref name="settleTime"/>; <see cref="TimeSpan.Zero"/> when that has passed.
    /// </summary>
    internal TimeSpan RemainingSettleTime(TimeSpan settleTime)
    {
        if (Volatile.Read(ref _stopSent) is not { } stop)
        {
            return TimeSpan.Zero;
        }

        var remaining = settleTime - _host.Clock.GetElapsedTime(stop.Timestamp);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    /// <summary>
    /// Records that the start of <paramref name="session"/> did not take effect — the device refused
    /// it, or the command could not be sent — so that session is not running.
    /// </summary>
    /// <returns>
    /// <c>false</c>, with nothing changed, when that session is no longer the current one: what is
    /// running now, if anything, is not that start's to clear.
    /// </returns>
    internal bool TryMarkStartRefused(StreamingSession session) =>
        TryChange(state => ReferenceEquals(state.Recorded, session)
            ? state.Settled(new StreamingSession(StreamingSessionKind.None))
            : null);

    /// <summary>
    /// Records that the live stream a stop was sent to is still running, because the device says so.
    /// </summary>
    /// <param name="stopped">What was current once the stop had been recorded.</param>
    /// <param name="running">The session the stop was sent to.</param>
    /// <returns>
    /// <c>false</c>, with nothing changed, when the session has moved on since that stop: what the
    /// device is streaming now is not what was stopped.
    /// </returns>
    internal bool TryMarkStopNotTaken(StreamingSession stopped, StreamingSession running)
    {
        lock (_transitions)
        {
            // Only a live stream comes back: an SD log owns the card's bus too, which the stop has
            // handed on, and where nothing was running there is nothing to bring back.
            return running.Kind == StreamingSessionKind.LiveStream
                ? TryChange(state => ReferenceEquals(state.Recorded, stopped) ? state.Settled(running) : null)
                : ReferenceEquals(Current, stopped);
        }
    }

    /// <summary>
    /// Ends the session because the connection ended. Sends nothing: there is no link to send a
    /// stop on, and <c>Disconnect()</c> does not send one either.
    /// </summary>
    /// <remarks>
    /// Without this the session outlived the connection: <see cref="IsStreaming"/> stayed
    /// <c>true</c> on a disconnected device, and after a reconnect that sends no stop
    /// (<see cref="DaqifiDevice.PreserveActiveStream"/>) <see cref="StartStreaming"/> returned
    /// without sending anything (issue #940). The snapshot for an automatic reconnect is taken
    /// before the device leaves its connected states, so it still records the session as it was at
    /// the drop.
    /// </remarks>
    internal void EndSessionOnConnectionEnd()
    {
        // What the next connection finds is not known to be what this one left.
        _liveStreamInterface = StreamInterface.Usb;
        BeginSdCardDoubt();

        EndSession();
    }

    private void EndSession() =>
        TryChange(state => state.Settled(new StreamingSession(StreamingSessionKind.None)));

    private int _streamingFrequency;

    /// <summary>Where <see cref="_streamingFrequency"/> came from.</summary>
    private enum FrequencySource
    {
        /// <summary>The default this device object was built with: Core's assumption.</summary>
        CoreDefault,

        /// <summary>Taken from the rate the device reports it has stored (<see cref="TryAdoptStoredFrequency"/>).</summary>
        Adopted,

        /// <summary>
        /// A rate somebody chose: a caller set it, or a stream was started at it. Only a rate that
        /// is not chosen gives way to the device's stored one. A chosen one is the caller's intent,
        /// and a reconnect has to restore it: a device that was power-cycled while it was away
        /// reports its 1 Hz boot default, and adopting that would resume the stream at 1 Hz.
        /// </summary>
        Chosen,
    }

    private FrequencySource _frequencySource = FrequencySource.CoreDefault;

    /// <summary>
    /// Makes every change to <see cref="_streamingFrequency"/> and <see cref="_frequencySource"/>
    /// one step, including the check that decides whether a device-reported rate may replace the
    /// current one: otherwise a caller's choice landing between that check and the write would be
    /// overwritten and relabelled as adopted. Never held across a call into the host.
    /// </summary>
    private readonly Lock _frequencyLock = new();

    /// <summary>
    /// Whether the rate is one this device object inherited from the device and nobody has
    /// chosen since. The device accepted it for whatever stream last set it, which says nothing
    /// about the interface and format the next start uses; see
    /// <see cref="LowerInheritedFrequency"/>.
    /// </summary>
    internal bool IsFrequencyInherited => _frequencySource == FrequencySource.Adopted;

    /// <inheritdoc cref="DaqifiStreamingDevice.SampleRateHz"/>
    internal int SampleRateHz
    {
        get => _streamingFrequency;
        set
        {
            // MaximumSampleRateHz is a mutable, unvalidated public property; sanitize the ceiling so
            // an uninitialized/invalid capabilities value (0 or negative) can't produce an
            // impossible range like "1..0" that rejects every valid frequency.
            var maximumSampleRateHz = Math.Max(1, _host.MaximumSampleRateHz);
            if (value < 1 || value > maximumSampleRateHz)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(SampleRateHz),
                    value,
                    DescribeRejectedFrequency(value, maximumSampleRateHz));
            }

            lock (_frequencyLock)
            {
                _streamingFrequency = value;
                _frequencySource = FrequencySource.Chosen;
                _rateChoices++;
            }
        }
    }

    /// <summary>
    /// How many times a caller has chosen a rate. Guarded by <see cref="_frequencyLock"/>.
    /// </summary>
    private long _rateChoices;

    /// <summary>The rate of a start, and the <see cref="_rateChoices"/> it was sent with.</summary>
    private readonly record struct StartRate(int Hz, long Choices);

    private StartRate RateOfAStartAt(int hz)
    {
        lock (_frequencyLock)
        {
            return new StartRate(hz, _rateChoices);
        }
    }

    /// <summary>
    /// Takes the rate of a start that has gone out as this device's rate, unless a caller has chosen
    /// another since it was sent. The rate a stream ran at counts as chosen: it is the one a
    /// reconnect resumes it at, whatever the device reports afterwards.
    /// </summary>
    private void CommitRate(StartRate rate)
    {
        lock (_frequencyLock)
        {
            if (_rateChoices == rate.Choices)
            {
                _streamingFrequency = rate.Hz;
                _frequencySource = FrequencySource.Chosen;
            }
        }
    }

    /// <summary>
    /// Sets the rate a new device object starts with. It is Core's assumption, not anyone's
    /// choice, so the device's own stored rate replaces it once that is read.
    /// </summary>
    /// <param name="frequencyHz">The default rate, validated as the setter validates it.</param>
    internal void SetDefaultFrequency(int frequencyHz)
    {
        // Runs only while the device is being constructed, before anything else can see it.
        SampleRateHz = frequencyHz;
        _frequencySource = FrequencySource.CoreDefault;
    }

    /// <summary>
    /// The rate a new device object starts at, and the rate every start sent before Core could
    /// read the device's stored one (#960).
    /// </summary>
    internal const int CoreDefaultFrequencyHz = 100;

    /// <summary>
    /// The rate the firmware stores from power-up until something starts a stream: 1 Hz
    /// (<c>COMMON_STREAMING_RUNTIME_DEFAULTS</c>, <c>CommonRuntimeDefaults.h</c> at v3.9.0).
    /// </summary>
    /// <remarks>
    /// The firmware itself calls it a placeholder that describes no real rate
    /// (<c>streaming.h</c>, <c>Streaming_NoteRateConfigured</c>): it is the one rate legal in every
    /// configuration, not one anybody asked for.
    /// </remarks>
    internal const int FirmwareBootDefaultStoredRateHz = 1;

    /// <summary>
    /// Takes the streaming rate the device reports it has stored (<c>SYSTem:STReam:START?</c>,
    /// firmware v3.9.0) as this device's rate, unless a rate has already been chosen here or the
    /// device has never had one configured.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Without this, a device that another client — or an SD log — had set to 1000 Hz was
    /// reported at Core's 100 Hz default, and the next start silently changed its rate (#960).
    /// </para>
    /// <para>
    /// A device nothing has started since power-up stores the
    /// <see cref="FirmwareBootDefaultStoredRateHz"/> placeholder, which is not adopted: doing so
    /// would make every freshly powered device stream at 1 Hz where Core has always started at
    /// 100 Hz. <paramref name="rateConfigured"/> is what tells it apart from a 1 Hz somebody did
    /// start at. When it is unknown — no trusted capability document, or one without the
    /// timing block — a reported 1 Hz is taken to be the placeholder, which reports a deliberate
    /// 1 Hz at Core's rate: what every connect reported before the device could be asked.
    /// </para>
    /// <para>
    /// Never throws: it runs inside the connect sequence, and a reply Core cannot use must not
    /// fail a connect that is otherwise fine. A rate outside <c>1..MaximumSampleRateHz</c> is left
    /// alone, and the ceiling is read once and the backing field assigned directly, for the same
    /// reason <see cref="SendTracked"/> gives. Adopting it does not count as choosing it,
    /// so a later read can still bring the rate up to date.
    /// </para>
    /// </remarks>
    /// <param name="frequencyHz">The rate the device reported, in Hz.</param>
    /// <param name="rateConfigured">
    /// Whether the device has had a rate configured since power-up, as its capability document
    /// states it; <c>null</c> when that is unknown.
    /// </param>
    /// <returns><c>true</c> when the rate was adopted.</returns>
    internal bool TryAdoptStoredFrequency(int frequencyHz, bool? rateConfigured)
    {
        var maximumSampleRateHz = Math.Max(1, _host.MaximumSampleRateHz);

        lock (_frequencyLock)
        {
            if (_frequencySource == FrequencySource.Chosen)
            {
                return false;
            }

            var isPlaceholder = rateConfigured == false
                                || (rateConfigured == null && frequencyHz == FirmwareBootDefaultStoredRateHz);
            if (isPlaceholder)
            {
                SafeTrace(
                    $"[{nameof(TryAdoptStoredFrequency)}] The device reports {frequencyHz} Hz but has had no rate "
                    + $"configured since power-up; keeping {_streamingFrequency} Hz.");
                return false;
            }

            if (frequencyHz < 1 || frequencyHz > maximumSampleRateHz)
            {
                SafeTrace(
                    $"[{nameof(TryAdoptStoredFrequency)}] Ignoring the device's stored streaming rate of {frequencyHz} Hz, "
                    + $"which is outside 1..{maximumSampleRateHz} Hz; keeping {_streamingFrequency} Hz.");
                return false;
            }

            _streamingFrequency = frequencyHz;
            _frequencySource = FrequencySource.Adopted;
            return true;
        }
    }

    /// <summary>
    /// Lowers an inherited rate to the most the device says it can stream in the configuration
    /// it is now set up for, or to <see cref="CoreDefaultFrequencyHz"/> when the device does not
    /// say.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An inherited rate was accepted for the stream that last set it, often a USB one, and an SD
    /// log can have a lower ceiling: on an NQ1 on firmware 3.9.0, one channel with onboard
    /// diagnostics off logs protobuf to the card at no more than 7,900 Hz
    /// (<c>Streaming_SdAdditiveCap_NQ1</c>, <c>streaming.h</c>), under what USB sustains. Sent as
    /// it is, the device refuses the start with <c>-222</c> and records nothing. Before #960 such
    /// a caller sent Core's 100 Hz default, so this keeps an inherited rate from turning a log
    /// that used to start into one that silently does not.
    /// </para>
    /// <para>
    /// With no usable ceiling — the reply was lost or cut short, it has no
    /// <c>current_max_rate_hz</c>, or that is <c>0</c> — nothing shows the inherited rate is safe,
    /// so a rate above <see cref="CoreDefaultFrequencyHz"/> is lowered to it: the rate this
    /// caller sent before #960. A rate at or below it is kept, since it asks less of the device.
    /// </para>
    /// <para>
    /// Only an inherited rate is lowered. A chosen one is the caller's to keep. Lowering leaves
    /// the rate inherited, not chosen: the start that sends it is what makes it the session's
    /// rate.
    /// </para>
    /// </remarks>
    /// <param name="maximumHz">
    /// The device's current maximum rate, in Hz; <c>null</c> when it could not be read.
    /// </param>
    /// <returns><c>true</c> when the rate was lowered.</returns>
    internal bool LowerInheritedFrequency(int? maximumHz)
    {
        lock (_frequencyLock)
        {
            return LowerInheritedFrequencyLocked(maximumHz);
        }
    }

    private bool LowerInheritedFrequencyLocked(int? maximumHz)
    {
        if (!IsFrequencyInherited)
        {
            return false;
        }

        var capKnown = maximumHz is > 0;
        var ceilingHz = capKnown ? maximumHz!.Value : CoreDefaultFrequencyHz;
        if (_streamingFrequency <= ceilingHz)
        {
            return false;
        }

        SafeTrace(
            $"[{nameof(LowerInheritedFrequency)}] Lowered the inherited streaming frequency from "
            + $"{_streamingFrequency} Hz to {ceilingHz} Hz, "
            + (capKnown
                ? "the most the device can stream as it is now configured. The device would have refused the higher rate and streamed nothing."
                : "Core's default, because the device did not report a usable maximum for how it is now configured."));
        _streamingFrequency = ceilingHz;
        return true;
    }

    /// <summary>
    /// The message for a rate the setter refuses, quoting the limit that the value actually
    /// broke rather than a figure that happens to be at hand.
    /// </summary>
    /// <remarks>
    /// Issue #899: a rejected <c>0</c> used to be reported as "must be between 1 and 22000 Hz
    /// (the device's maximum sampling rate)" while the live cap was 5713 Hz — two numbers, one
    /// of them irrelevant to the value given and the other not the one that governs a start. A
    /// value below 1 is refused by the lower bound alone, so the ceiling has no bearing on it;
    /// a value above the ceiling is refused by the ceiling, and the message adds the cap the
    /// enabled channels impose because that is the figure a caller choosing a rate needs next.
    /// </remarks>
    private string DescribeRejectedFrequency(int value, int maximumSampleRateHz)
    {
        if (value < 1)
        {
            return "Streaming frequency must be at least 1 Hz.";
        }

        var message =
            $"Streaming frequency must be at most {maximumSampleRateHz} Hz, the device's absolute sampling-rate ceiling.";

        // A cap of 0 means nothing is enabled, so there is no sustainable rate to quote; a cap
        // equal to the ceiling means the device has said nothing that narrows it. Neither adds
        // anything the caller can act on.
        var capHz = _host.CurrentMaximumSampleRateHz;
        return capHz > 0 && capHz < maximumSampleRateHz
            ? message
              + $" The channels enabled right now sustain at most {capHz} Hz, which is what"
              + " starting a stream lowers the rate to."
            : message;
    }

    /// <inheritdoc cref="DaqifiStreamingDevice.StartStreaming"/>
    /// <returns>
    /// The session that is running, and whether this call started it rather than found it.
    /// </returns>
    internal (StreamingSession Session, bool Started) StartStreaming()
    {
        while (true)
        {
            _host.EnsureConnected();

            // What a start has to ask the device object first, and only a start does. Done before
            // the claim, so that a caller held up here holds up nobody else; nothing it does is
            // visible to a stream another caller starts meanwhile.
            int? ceilingHz = null;
            if (NeedsStart(Current))
            {
                // Before anything about the session changes, and before the start command is sent:
                // a stream start whose frames nothing reads is a running session that delivers
                // nothing, with no error anywhere (issue #975). A reader that cannot start throws
                // here instead.
                _host.EnsureMessageReaderRunning();
                ceilingHz = _host.CurrentMaximumSampleRateHz;
            }

            lock (_transitions)
            {
                if (Current is var running && !NeedsStart(running))
                {
                    return (running, false);
                }

                SendHeldBackStop();

                if (ceilingHz is { } ceiling && TryStartStreaming(ceiling) is { } started)
                {
                    return (started, true);
                }
            }

            // The session that was running has ended since, or the connection has: decide again
            // from what is there now.
        }
    }

    /// <summary>
    /// Begins a live session and sends its start, unless the connection ends first. Runs under
    /// <see cref="_transitions"/>.
    /// </summary>
    private StreamingSession? TryStartStreaming(int ceilingHz)
    {
        var before = Volatile.Read(ref _state);

        // One value for the decoder and the wire: re-reading the rate for each would let a
        // caller's change in between configure the decoder for one rate and start the device
        // at another, or send a rate the cap never saw.
        var rate = ClampRateForThisStart(ceilingHz);

        var session = new StreamingSession(StreamingSessionKind.LiveStream);
        return TryRecordAndSend(before, session, ScpiMessageProducer.StartStreaming(rate.Hz), rate) ? session : null;
    }

    /// <summary>
    /// Lowers the live rate to what the channel set about to stream can sustain, when it does
    /// not already fit.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the one place the cap cannot be forgotten, which is why it is here and not left
    /// to the caller (issue #899). The rate the setter validates against is the board's
    /// absolute ceiling — 22000 Hz on an NQ1, reachable with almost nothing enabled — so a rate
    /// that is perfectly legal to <i>set</i> can still be more than the enabled channels
    /// sustain. Since firmware v3.5.0 the device does not degrade gracefully there: it answers
    /// the start with SCPI <c>-222</c> and streams nothing, leaving a caller watching a session
    /// that reports itself as running and never delivers a sample. Measured on an NQ1 running
    /// firmware 3.8.0 with two analog channels enabled: 6924 Hz gave 69,198 samples in 5 s,
    /// 10000 Hz gave none.
    /// </para>
    /// <para>
    /// Lowering rather than throwing is deliberate. The rate is an upper bound a caller asks
    /// for, not a contract the device ever promised to honour, and it is readable afterwards
    /// through <see cref="SampleRateHz"/> — so a caller who cares can check what it got,
    /// while one who does not still gets data. Throwing would turn every ordinary
    /// "set a high rate, then enable channels" sequence into an exception every caller has to
    /// handle, to arrive at the same rate this picks for them.
    /// </para>
    /// <para>
    /// The adjusted value is later assigned to the backing field rather than through the validating
    /// <see cref="SampleRateHz"/> setter, for the reason
    /// <see cref="SendTracked"/> spells out: that setter re-reads
    /// <see cref="DeviceCapabilities.MaximumSampleRateHz"/>, and a cap already bounded by one read
    /// of it must not be able to fail against another. A cap of <c>0</c> — nothing enabled —
    /// leaves the rate alone; see <see cref="SampleRateCap.Enforce"/>.
    /// </para>
    /// </remarks>
    /// <param name="ceilingHz">The most the enabled channel set can sustain, in Hz.</param>
    /// <returns>
    /// The rate this start runs at. It becomes this device's rate when the start goes out
    /// (<see cref="CommitRate"/>).
    /// </returns>
    private StartRate ClampRateForThisStart(int ceilingHz)
    {
        // The ceiling was read first, outside the lock (that calls into the host); the rate it is
        // applied to is read inside, so a caller's change landing during the ceiling read is the
        // rate that gets clamped rather than being overwritten by a clamp of the old one.
        StartRate rate;
        int? adjustedFromHz;
        lock (_frequencyLock)
        {
            (var newRateHz, adjustedFromHz) = SampleRateCap.Enforce(_streamingFrequency, ceilingHz);
            rate = new StartRate(newRateHz, _rateChoices);
        }

        if (!adjustedFromHz.HasValue)
        {
            return rate;
        }

        SafeTrace(
            $"[{nameof(StartStreaming)}] Lowered the streaming frequency from {adjustedFromHz.Value} Hz "
            + $"to {rate.Hz} Hz, the most the enabled channel set can sustain. The device would have "
            + "refused the higher rate and streamed nothing.");
        return rate;
    }

    /// <summary>
    /// Resets everything that is scoped to one streaming session, so the frames that follow are
    /// decoded against this session rather than the last one.
    /// </summary>
    /// <remarks>
    /// Shared by <see cref="StartStreaming"/> and by the tracking of a start-streaming command
    /// sent directly through <c>Send</c>. It is one method precisely so the two cannot
    /// drift: a raw-started stream that skipped this would reconstruct timestamps from the
    /// previous session's anchor and re-use its gap detector, producing samples stamped with
    /// times that never happened — silently.
    /// </remarks>
    private void BeginStreamingSession(int rateHz) =>
        _host.BeginDecoderSession(rateHz);

    /// <inheritdoc cref="DaqifiStreamingDevice.StopStreaming"/>
    internal void StopStreaming()
    {
        _host.EnsureConnected();

        lock (_transitions)
        {
            if (!IsStreaming)
            {
                SendHeldBackStop();
                return;
            }

            if (IsLoggingToSdCard)
            {
                _host.EndSdCardLogSession();
                return;
            }

            SendStreamStop();
        }
    }

    /// <summary>
    /// Stops the stream as <see cref="StopStreaming"/> does, and sends the stop even when no
    /// session is recorded.
    /// </summary>
    /// <returns>
    /// The session the stop was sent to, and what was current once it was: what
    /// <see cref="TryMarkStopNotTaken"/> needs.
    /// </returns>
    internal (StreamingSession Running, StreamingSession Stopped) StopStreamingInAnyCase()
    {
        lock (_transitions)
        {
            var running = Current;
            if (running.Kind == StreamingSessionKind.None)
            {
                SendStreamStop();
            }
            else
            {
                StopStreaming();
            }

            return (running, Current);
        }
    }

    #region Session state tracking for commands sent directly (issue #379)

    /// <summary>
    /// Sends a text command and updates the streaming-session view from it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>Send</c> is public on the device and is a perfectly ordinary way to drive it — the
    /// example CLI does the whole job that way — but a session driven through it used to be
    /// completely invisible: <see cref="IsStreaming"/> stayed <c>false</c> while data poured in,
    /// and the enabled-channel set stayed empty. That mattered once reconnect arrived (issue
    /// #379). <see cref="SessionCommandInterpreter"/> reads the commands that define a session;
    /// this method applies what they imply, so the same state is updated that
    /// <see cref="StartStreaming"/> / <see cref="StopStreaming"/> and
    /// <see cref="DaqifiStreamingDevice.EnableChannel"/> would have set.
    /// </para>
    /// <para>
    /// Only those commands are interpreted, and only after the send itself has succeeded.
    /// Everything else passes through untouched.
    /// </para>
    /// <para>
    /// <b>What equivalence with the typed API covers.</b> Each typed method was walked and every
    /// effect beyond setting a flag accounted for, so this is a stated scope rather than a
    /// hopeful one:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <see cref="StartStreaming"/> — the whole per-session reset (timestamp anchor and tick
    /// frequency, gap detector, warmup guard and its counter, decode-failure count) is shared
    /// through <see cref="BeginStreamingSession"/> and runs here too. Skipping it was a real
    /// defect: frames decoded against a previous session's anchor carry times that never
    /// happened.
    /// </description></item>
    /// <item><description>
    /// <see cref="StopStreaming"/> — for a live stream, does nothing beyond ending the session, so
    /// ending it here is complete. For an SD log it also restores the device's configuration, and
    /// that is deliberately not replayed: a raw command sends what it was given and no more. The
    /// session still ends, because a stop that reached the device has closed the log and left the
    /// card free (issue #932), and <see cref="DaqifiDevice.InitializeAsync"/> relies on that: it
    /// sends its stop through <c>Send</c> and repairs the format and routing itself.
    /// </description></item>
    /// <item><description>
    /// <see cref="DaqifiStreamingDevice.EnableChannels"/> — records <see cref="IChannel.IsEnabled"/>
    /// when its mask goes out. A raw mask is recorded the same way
    /// (<see cref="IStreamingSessionHost.TrackAdcEnableMask"/>), on every analog channel, because the
    /// firmware treats the mask as a set-replace.
    /// </description></item>
    /// </list>
    /// <para>
    /// Running after the send is safe rather than merely convenient. A string command is handed
    /// to the background producer, so it has not reached the wire when this runs, and the device
    /// cannot answer a command it has not received; on the producer-less path that writes
    /// synchronously there is no message consumer decoding frames at all. Either way no frame
    /// can be decoded between the send and the state it should be decoded against.
    /// </para>
    /// <para>
    /// The sampling ceiling is read exactly once and handed to the interpreter, which validates
    /// the rate against it; the value that comes back is then assigned to the backing field
    /// rather than through the validating <see cref="SampleRateHz"/> setter. That setter
    /// re-reads <see cref="DeviceCapabilities.MaximumSampleRateHz"/>, which is a
    /// mutable public property — so validating against one read and assigning through a setter
    /// that takes another would let a concurrent capabilities update throw out of a <c>Send</c>
    /// whose command has already gone to the device. Tracking a command must never be able to
    /// fail the send that carried it.
    /// </para>
    /// </remarks>
    /// <param name="command">The command's text.</param>
    /// <param name="send">
    /// Sends it, and returns whether it was held back instead. Given what to replay it through if
    /// it is, which is <c>null</c> for a command that does not change the session. What it throws
    /// leaves the session as it was.
    /// </param>
    internal void SendTracked(string? command, Func<ITrackedSend?, bool> send)
    {
        var effect = SessionCommandInterpreter.Interpret(command, _host.MaximumSampleRateHz);

        switch (effect.Kind)
        {
            case SessionCommandEffectKind.StopStreaming:
                lock (_transitions)
                {
                    SendStartOrStop(StreamingSessionKind.None, default, send);
                }

                break;

            case SessionCommandEffectKind.StartStreaming:
                lock (_transitions)
                {
                    if (_typedSend == null)
                    {
                        SendHeldBackStop();
                    }

                    SendStartOrStop(
                        StreamingSessionKind.LiveStream, RateOfAStartAt(effect.SampleRateHz), send);
                }

                break;

            case SessionCommandEffectKind.UnusableStreamingStart:
                send(null);
                SafeTrace(
                    $"[{nameof(SendTracked)}] Ignoring a start-streaming command with an unusable rate "
                    + $"('{effect.RejectedRate}'); the session state is unchanged.");
                break;

            case SessionCommandEffectKind.SetAdcEnableMask:
                var mask = _host.TrackAdcEnableMask(effect.AdcEnableMask);
                try
                {
                    send(mask);
                }
                catch
                {
                    mask.NotSent(null);
                    throw;
                }

                break;

            case SessionCommandEffectKind.SelectStreamInterface:
                send(new TrackedCommand(wentOut: () =>
                {
                    if (effect.StreamInterface is { } selected)
                    {
                        _liveStreamInterface = selected;
                    }
                    else if (CardSelectedForLiveStream)
                    {
                        _liveStreamInterface = StreamInterface.Usb;
                    }
                }));
                break;

            default:
                send(null);
                break;
        }
    }

    /// <summary>
    /// Sends a start or a stop, and records the session it begins, whether it goes out or is held
    /// back. Runs under <see cref="_transitions"/>.
    /// </summary>
    private void SendStartOrStop(StreamingSessionKind kind, StartRate rate, Func<ITrackedSend?, bool> send)
    {
        // A typed start or stop has recorded its session already; a raw one does it here, once it
        // has been sent. A restart while already streaming is not a session boundary — the typed
        // API cannot even express it (StartStreaming returns early) — so there is nothing to
        // re-anchor and recording the new rate is all that is warranted.
        var typed = _typedSend is { } pending
            && (kind == StreamingSessionKind.None) == (pending.Session.Kind == StreamingSessionKind.None)
                ? pending
                : null;
        if (typed != null)
        {
            // This one only: what an override sends from inside it is not the typed call's command.
            _typedSend = null;
        }

        var before = typed?.Before ?? Volatile.Read(ref _state);
        var isRestart = kind != StreamingSessionKind.None && before.Recorded.Kind != StreamingSessionKind.None;
        var session = typed?.Session ?? (isRestart ? before.Recorded : new StreamingSession(kind));

        var command = new StartOrStop(this, before, session, typed?.Rate ?? rate, typed);
        var heldBack = send(command);

        // Only while nothing has ended the session meanwhile. The epoch says so: the connection's
        // end moves it on, and a held-back command that will not be sent does not.
        var epoch = typed != null ? before.Epoch + 1 : before.Epoch;
        TryChange(state => state.Epoch != epoch ? null
            : heldBack ? new State(session, typed?.Before.OnDevice ?? state.OnDevice, before.Epoch, command)
            : typed != null ? null
            : state.Settled(session));
    }

    /// <summary>
    /// A start or a stop on its way to the device. Everything it changes besides the session
    /// changes when it goes out.
    /// </summary>
    /// <param name="controller">The controller whose session it changes.</param>
    /// <param name="before">The state it was sent in.</param>
    /// <param name="session">The session a start is for, or the idle time a stop begins.</param>
    /// <param name="rate">The rate of a start.</param>
    /// <param name="typed">The typed call it came from, if it did not come from a raw command.</param>
    private sealed class StartOrStop(
        StreamingSessionController controller, State before, StreamingSession session, StartRate rate, TypedSend? typed)
        : ITrackedSend
    {
        private bool IsStart => session.Kind != StreamingSessionKind.None;

        private bool IsOvertaken => Volatile.Read(ref controller._state).Epoch != before.Epoch;

        public void GoOut(Action send)
        {
            ThrowIfSdCardInDoubt(startWasHeldBack: false);

            if (typed is not { DecoderBegun: true })
            {
                BeginDecoder(before.OnDevice);
            }

            SetUpLiveStream();
            send();
            controller.NoteOut(session, rate);
        }

        public void Replay(Action send)
        {
            // Outside the lock: starting the reader can raise an error to the application. A raw
            // capture stopped it on purpose, so a typed start could not check it before now, and
            // without it the stream would deliver nothing (issue #975).
            if (IsStart && typed != null && !controller._host.ReaderRunsForHeldBackStart(NotSent))
            {
                return;
            }

            lock (controller._transitions)
            {
                if (IsOvertaken)
                {
                    SafeTrace(
                        $"[{nameof(SendTracked)}] Dropped a {(IsStart ? "start" : "stop")} that was held back behind "
                        + "another operation: the session has changed since it was sent.");
                    return;
                }

                ThrowIfSdCardInDoubt(startWasHeldBack: true);

                var state = Volatile.Read(ref controller._state);

                // It was recorded behind a stop, which should have gone out by now. One that was
                // lost on the way goes out here.
                if (IsStart
                    && before.Recorded.Kind == StreamingSessionKind.None
                    && state.OnDevice.Kind != StreamingSessionKind.None
                    && !ReferenceEquals(state.OnDevice, session))
                {
                    controller._host.SendNow(ScpiMessageProducer.StopStreaming);
                }

                if (ReferenceEquals(state.Recorded, session))
                {
                    BeginDecoder(state.OnDevice);
                }

                SetUpLiveStream();
                send();

                controller.TryChange(now => now.Epoch != before.Epoch ? null : now with
                {
                    OnDevice = session,
                    Last = ReferenceEquals(now.Last, this) ? null : now.Last,
                });
                controller.NoteOut(session, rate);
            }
        }

        /// <remarks>
        /// Only the command recorded last takes the record back: one that others were recorded
        /// behind is no longer what the record says. Takes no lock, so that a teardown can call it.
        /// </remarks>
        public void NotSent(Exception? reason)
        {
            // Before the session ends, so that whoever sees it ended can already see why: a
            // StartStreamingAsync that is still confirming this start throws it.
            if (IsStart && controller.IsStartHeldBack(session))
            {
                session.StartNotSent = reason;
            }

            controller.TryChange(state => ReferenceEquals(state.Last, this)
                ? new State(state.OnDevice, state.OnDevice, state.Epoch, null)
                : null);
        }

        /// <summary>A raw start sends what it was given and no more.</summary>
        private bool IsTypedLiveStart => typed != null && session.Kind == StreamingSessionKind.LiveStream;

        private void ThrowIfSdCardInDoubt(bool startWasHeldBack)
        {
            if (IsTypedLiveStart)
            {
                controller.ThrowIfSdCardInDoubt(startWasHeldBack);
            }
        }

        /// <summary>
        /// Part of the start, so that nothing comes between the two and neither goes out without the
        /// other.
        /// </summary>
        private void SetUpLiveStream()
        {
            if (IsTypedLiveStart)
            {
                controller.SetUpLiveStream();
            }
        }

        /// <summary>
        /// Sets the decoder up for a live session that is not on the device yet. Ahead of the send,
        /// and so ahead of the session counting as out: what is counted from here on is its own.
        /// </summary>
        private void BeginDecoder(StreamingSession onDevice)
        {
            if (session.Kind == StreamingSessionKind.LiveStream && !ReferenceEquals(onDevice, session))
            {
                controller.BeginStreamingSession(rate.Hz);
            }
        }
    }

    #endregion

    #region Session restore after an automatic reconnect (issue #379)

    /// <summary>
    /// What the streaming session looked like at the instant the connection dropped. Null until
    /// a drop is detected with reconnect enabled.
    /// </summary>
    private volatile StreamingSessionSnapshot? _sessionSnapshot;

    /// <inheritdoc cref="DaqifiStreamingDevice.CaptureSessionSnapshot"/>
    internal void CaptureSessionSnapshot() =>
        _sessionSnapshot = StreamingSessionSnapshot.Capture(
            _host.SnapshotChannels(), IsStreaming, IsLoggingToSdCard, _host.IsEnableRequested);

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
    internal async Task<bool> RestoreSessionSnapshotAsync(
        ReconnectOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);

        // The session ended with the connection (EndSessionOnConnectionEnd), so nothing is
        // recorded as running here and the StartStreaming() below is not a silent no-op. This
        // repeats it for a caller that reaches this method without a state change.
        EndSession();

        var snapshot = _sessionSnapshot;
        if (snapshot == null)
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Normalize to a known state before re-applying: whatever the device came back with is
        // not necessarily what it had, and the enable commands are set-replace anyway. The
        // channel list is read afterwards so the plan is built against the post-reset objects.
        _host.DisableAllChannels();

        var plan = snapshot.PlanRestore(_host.SnapshotChannels(), options);
        if (plan.ChannelsToEnable.Count > 0)
        {
            _host.EnableChannels(plan.ChannelsToEnable);
        }

        cancellationToken.ThrowIfCancellationRequested();

        // An SD log that initialization did not stop (PreserveActiveStream) may still be running
        // on the device. A start sent now would go to a device that is writing to the card, and
        // would record a live stream that delivers nothing. So nothing is sent and nothing is
        // reported as resumed. The session stays ended, as on a new device object (issue #940).
        var resumeStreaming =
            plan.ResumeStreaming && !(snapshot.WasLoggingToSdCard && _host.PreserveActiveStream);

        if (resumeStreaming)
        {
            // An initialization that observes has not done it.
            await _host.SwitchSdLoggingOffBeforeStartAsync(cancellationToken).ConfigureAwait(false);
            StartStreaming();
        }

        return resumeStreaming;
    }

    #endregion
}
