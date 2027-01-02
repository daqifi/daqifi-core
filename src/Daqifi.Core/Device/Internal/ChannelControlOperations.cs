using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// The channel-control half of <see cref="IStreamingDevice"/> — analog/digital enable, DIO
/// direction and level, PWM, and the analog output — extracted from
/// <see cref="DaqifiStreamingDevice"/> (#344) so the device delegates rather than hosts it.
/// Owns the PWM frequency bookkeeping that goes with those commands.
/// </summary>
/// <remarks>
/// <para>
/// Everything here reaches the device through <see cref="IDeviceOperationHost"/>, so each
/// command still passes through the device's own virtual <c>Send</c> and the same channels
/// lock the status-frame resync uses (#409).
/// </para>
/// <para>
/// Each command also runs as one step under <see cref="_commandGate"/>: what it reads or
/// records in channel state and the command it sends happen with no other channel command in
/// between. See that field for the interleavings it closes.
/// </para>
/// </remarks>
internal sealed class ChannelControlOperations
{
    /// <summary>
    /// The maximum analog channel number that can be encoded in the ADC enable bitmask.
    /// The mask is a 32-bit value (<c>1u &lt;&lt; ChannelNumber</c>), so channel numbers must be 0-31.
    /// Shared with the device's tracking of a raw ADC-enable command, which decodes the same mask.
    /// </summary>
    internal const int MaxAdcBitmaskChannel = 31;

    /// <summary>
    /// How long to wait for the device's answer to an analog-output readback. The query reads
    /// a value already held in RAM, so this only needs to cover the round trip.
    /// </summary>
    private static readonly TimeSpan AnalogOutputResponseTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Cap on the error-queue drain before an analog-output readback. A healthy device converges
    /// on the first read; same value as <see cref="DeviceAdministrationOperations"/>' own cap.
    /// </summary>
    private const int ErrorQueueDrainCap = 16;

    /// <summary>
    /// Inactivity window that ends an analog-output readback's exchange. Longer than the 250 ms
    /// default so the <c>SYSTem:ERRor?</c> verdict, which comes after the value (and after an echo
    /// on a device that echoes), is still inside the exchange rather than arriving after it ended.
    /// Same value as the diagnostics settings' confirmation window.
    /// </summary>
    private static readonly TimeSpan AnalogOutputCompletionTimeout = TimeSpan.FromSeconds(1);

    private readonly IDeviceOperationHost _host;

    /// <summary>
    /// Held by every channel command from the state it computes or checks, through its send, to
    /// the state it records — so the last command sent is always the one whose state Core holds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Without it, two calls on different threads could each be right on their own and wrong
    /// together. An enable computes its ADC mask from every channel, so one call enabling
    /// channel 1 computes {1}, a second enabling channel 2 computes {1,2}, and if the first send
    /// lands last the device ends on {1} while Core says channel 2 is on. A send-then-record
    /// command (direction, level, PWM, analog output) could send first, have a second call send
    /// and record, and then record its own value over the one the device took last. And a digital
    /// write could pass the PWM guard just before a PWM enable recorded, then go out to a pin the
    /// firmware ignores it on (#449).
    /// </para>
    /// <para>
    /// A separate lock rather than the channels lock, because <see cref="IDeviceOperationHost.Send{T}"/>
    /// must not run under that one (#409): the status-frame resync takes it on the consumer
    /// thread. This one is taken only by the commands here — from a caller's thread, or the
    /// reconnect's session restore — never by the consumer thread, and always before the
    /// channels lock, never inside it. <c>Send</c> queues rather than waits, so nothing held
    /// under it blocks on another thread. The disconnect resets
    /// (<see cref="ResetPwmEnabled"/>, <see cref="ResetSentPwmFrequency"/>) stay off it: they
    /// run from the state-change hook, which must not wait behind a caller's send.
    /// </para>
    /// </remarks>
    private readonly Lock _commandGate = new();

    /// <summary>
    /// The state Core records for the commands sent here, once they have gone out.
    /// </summary>
    private readonly CommandedState<HashSet<int>> _enabledAnalog;

    /// <inheritdoc cref="_enabledAnalog"/>
    private readonly CommandedState<HashSet<int>> _enabledDigital;

    /// <inheritdoc cref="_enabledAnalog"/>
    private readonly CommandedState<int> _pwmFrequency;

    /// <inheritdoc cref="_enabledAnalog"/>
    private readonly ConditionalWeakTable<DigitalChannel, PinState> _pins = new();

    /// <summary>The commanded state of one digital pin.</summary>
    private sealed class PinState(ChannelControlOperations operations, DigitalChannel channel)
    {
        // Under the channels lock, which is the lock the status-frame resync of these properties
        // writes under — the discipline SetChannelsEnabled already follows for IsEnabled (#409).
        internal CommandedState<ChannelDirection> Direction { get; } = new(
            () => channel.StoredDirection,
            direction => operations._host.WithChannelsLock(() =>
            {
                // The firmware ignores the write while PWM drives the pin. It was checked when the
                // command was sent, but a PWM-off it was held back behind can have been dropped.
                if (!channel.IsPwmEnabled)
                {
                    var before = channel.StoredDirection;
                    channel.ApplyDirection(direction);
                    var after = channel.StoredDirection;
                    if (before != after)
                    {
                        operations.NoteChange(ChannelStateChangedEventArgs.ForDirection(channel, after));
                    }
                }
            }),
            recorded: operations.RaiseStateChanges,
            turnCame: () => operations.RefuseHeldBackWriteDuringPwm(channel));

        internal CommandedState<bool> Pwm { get; } = new(
            () => channel.IsPwmEnabled,
            enabled => operations.RecordPwmEnabled(channel, enabled),
            recorded: operations.RaiseStateChanges);

        internal CommandedState<int> PwmDutyCycle { get; } = new(
            () => channel.PwmDutyCyclePercent,
            percent =>
            {
                // Under this state's own lock, which every duty-cycle record takes, so before and
                // after are this record's own.
                var before = channel.PwmDutyCyclePercent;
                channel.PwmDutyCyclePercent = percent;
                var after = channel.PwmDutyCyclePercent;
                if (before != after)
                {
                    operations.NoteChange(ChannelStateChangedEventArgs.ForPwmDutyCycle(channel, after));
                }
            },
            recorded: operations.RaiseStateChanges);
    }

    internal ChannelControlOperations(IDeviceOperationHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _enabledAnalog = EnabledChannels(ChannelType.Analog);
        _enabledDigital = EnabledChannels(ChannelType.Digital);
        _pwmFrequency = new CommandedState<int>(
            () => PwmFrequencyHz,
            hz =>
            {
                var before = PwmFrequencyHz;
                PwmFrequencyHz = hz;
                if (before != hz)
                {
                    NoteChange(ChannelStateChangedEventArgs.ForPwmFrequency(hz));
                }
            },
            recorded: RaiseStateChanges);
    }

    private CommandedState<HashSet<int>> EnabledChannels(ChannelType type) => new(
        () => ReadEnabled(type),
        enabled => _host.WithChannelsLock(() =>
        {
            var changes = new List<Action>();
            foreach (var channel in _host.SnapshotChannels())
            {
                if (channel.Type == type)
                {
                    var before = channel.IsEnabled;
                    SetEnabled(channel, enabled.Contains(channel.ChannelNumber));
                    var after = channel.IsEnabled;
                    if (before != after)
                    {
                        var change = ChannelStateChangedEventArgs.ForEnabled(channel, after);
                        changes.Add(() => _host.RaiseChannelStateChanged(change));
                    }
                }
            }

            NoteChanges(changes);
        }),
        // Judged when the command goes out, in the order commands reach the device: one held
        // back behind an operation can land after a start or a stop that operation sent. The
        // firmware refuses a channel enable while acquiring and keeps its set (#1079).
        takesEffect: () => !_host.IsAcquiringOnDevice,
        recorded: RaiseStateChanges);

    /// <summary>
    /// What raises each change recorded and not yet raised, as
    /// <see cref="DaqifiStreamingDevice.ChannelStateChanged"/> or, for the voltage of an analog
    /// output, as its <see cref="IChannel.SampleReceived"/>, in the order they were recorded. One
    /// entry holds all that one command changed (<see cref="NoteChanges"/>). Added
    /// to under the lock of the state that changed, run by <see cref="RaiseStateChanges"/> with no
    /// lock held.
    /// </summary>
    private readonly ConcurrentQueue<Action> _stateChanges = new();

    /// <summary>1 while a thread is raising <see cref="_stateChanges"/>; 0 otherwise.</summary>
    private int _raisingStateChanges;

    /// <summary>
    /// Queues a change to raise, carrying the state it changed to as it was recorded, so a later
    /// change cannot alter what this one reports.
    /// </summary>
    private void NoteChange(ChannelStateChangedEventArgs change)
    {
        _stateChanges.Enqueue(() => _host.RaiseChannelStateChanged(change));
    }

    /// <summary>
    /// Queues every change of one command as one, once the last of them has been recorded. Another
    /// thread can already be raising, and takes what is queued at once: queued one by one, the first
    /// change could reach a handler while the later channels still have their old state.
    /// </summary>
    /// <param name="raises">What raises each change, in channel order.</param>
    private void NoteChanges(List<Action> raises)
    {
        if (raises.Count > 0)
        {
            _stateChanges.Enqueue(() => raises.ForEach(static raise => raise()));
        }
    }

    /// <summary>
    /// Raises the changes queued so far, one at a time and in order, with no lock held.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A command that goes out at once records under <see cref="_commandGate"/>, which a handler
    /// must not run under: it would hold up every other channel command for as long as the handler
    /// takes. Such a command raises its changes once it has released the gate
    /// (<see cref="EnterCommandGate"/>), so they are left queued here until then.
    /// </para>
    /// <para>
    /// One thread raises at a time, so subscribers see the changes in the order they were recorded
    /// and never two at once. A thread that finds another raising leaves its changes to that one,
    /// which looks at the queue again after letting go, so none is left behind. A handler that
    /// sends a channel command is on the raising thread, so that command's changes are raised
    /// after the handler returns, not inside it.
    /// </para>
    /// </remarks>
    private void RaiseStateChanges()
    {
        if (_commandGate.IsHeldByCurrentThread)
        {
            return;
        }

        while (!_stateChanges.IsEmpty)
        {
            if (Interlocked.CompareExchange(ref _raisingStateChanges, 1, 0) != 0)
            {
                return;
            }

            try
            {
                while (_stateChanges.TryDequeue(out var raise))
                {
                    raise();
                }
            }
            finally
            {
                Volatile.Write(ref _raisingStateChanges, 0);
            }
        }
    }

    /// <summary>
    /// Enters <see cref="_commandGate"/> for a command that records state. Disposing the result
    /// releases the gate, then raises the changes the command recorded.
    /// </summary>
    private CommandGateScope EnterCommandGate()
    {
        _commandGate.Enter();
        return new CommandGateScope(this);
    }

    /// <summary>Holds <see cref="_commandGate"/> until disposed. See <see cref="EnterCommandGate"/>.</summary>
    private readonly ref struct CommandGateScope(ChannelControlOperations operations)
    {
        public void Dispose()
        {
            operations._commandGate.Exit();
            operations.RaiseStateChanges();
        }
    }

    private HashSet<int> ReadEnabled(ChannelType type) => _host.SnapshotChannels()
        .Where(channel => channel.Type == type && channel.IsEnabled)
        .Select(channel => channel.ChannelNumber)
        .ToHashSet();

    private static void SetEnabled(IChannel channel, bool enabled)
        => (channel as IChannelEnablementNotifier)?.SetEnabled(enabled);

    /// <summary>
    /// The state there will be when what this flow sends next goes out: what has been requested, or
    /// what the device has for the flow whose operation the requests are held back behind, because
    /// its own commands go out ahead of them.
    /// </summary>
    private T AheadOfNextSend<T>(CommandedState<T> state)
        => _host.SendsAreNeverHeldBack ? state.Recorded : state.Requested;

    /// <summary>Whether a channel will be enabled when what this flow sends next goes out.</summary>
    internal bool IsEnabledAheadOfNextSend(IChannel channel)
        => _host.SendsAreNeverHeldBack ? channel.IsEnabled : IsEnableRequested(channel);

    /// <summary>
    /// Whether a channel is enabled, or has been asked to be by a command that is held back: what its
    /// caller wants, whether or not that goes out.
    /// </summary>
    internal bool IsEnableRequested(IChannel channel) => channel.Type switch
    {
        ChannelType.Analog => _enabledAnalog.Requested.Contains(channel.ChannelNumber),
        ChannelType.Digital => _enabledDigital.Requested.Contains(channel.ChannelNumber),
        _ => channel.IsEnabled,
    };

    /// <summary>
    /// A raw ADC enable mask, which is recorded and built on like a typed one. Every bit of it is
    /// kept: a channel it names can become known before it goes out.
    /// </summary>
    internal TrackedCommand RawAdcMask(uint mask)
    {
        var enabled = Enumerable.Range(0, MaxAdcBitmaskChannel + 1)
            .Where(number => (mask & (1u << number)) != 0)
            .ToHashSet();

        return _enabledAnalog.Command(enabled, _ => enabled);
    }

    private PinState Pin(DigitalChannel channel)
        => _pins.GetValue(channel, pin => new PinState(this, pin));

    /// <inheritdoc cref="IStreamingDevice.PwmFrequencyHz" />
    internal int PwmFrequencyHz { get; private set; } = DaqifiStreamingDevice.DefaultPwmFrequencyHz;

    /// <summary>
    /// The PWM frequency actually sent to the device this connection, or <c>null</c> if none has
    /// been sent yet (also reset to <c>null</c> on disconnect). Distinct from
    /// <see cref="PwmFrequencyHz"/>, which carries a session default before anything is sent —
    /// this drives the skip-if-unchanged guard so a fresh connection always sends. See #345.
    /// </summary>
    private int? _lastSentPwmFrequencyHz;

    /// <summary>
    /// Clears the "already-sent" PWM frequency cache, so the next <see cref="SetPwmFrequency"/>
    /// sends even if the value is unchanged. Called on any transition away from Connected —
    /// after one the device's runtime PWM state is no longer trustworthy. See #345.
    /// </summary>
    /// <remarks>
    /// Under the channels lock, the lock <see cref="SetPwmFrequency"/> records under, for the
    /// reason <see cref="ResetPwmEnabled"/> gives: a frequency whose send returned just as the
    /// link dropped either records before this reset, which then clears it, or after it, where
    /// it sees the device is no longer connected and records nothing.
    /// </remarks>
    internal void ResetSentPwmFrequency() => _host.WithChannelsLock(() => _lastSentPwmFrequencyHz = null);

    /// <summary>
    /// Records PWM as off on every digital channel. Called on any transition away from
    /// Connected, together with <see cref="ResetSentPwmFrequency"/>: a device that restarted
    /// while the link was down has PWM off, and a channel still marked PWM would make Core
    /// refuse digital commands for a pin that is not in PWM mode. A device that only lost the
    /// link keeps PWM running; the next connect asks it (<see cref="ReadPwmEnabledAsync"/>).
    /// See #945.
    /// </summary>
    /// <remarks>
    /// Runs under the channels lock, the lock <see cref="SetPwmEnabled"/> records under, so a
    /// reset and a record cannot interleave: an enable whose send returned just as the link
    /// dropped either records before this reset, which then clears it, or after it, where it
    /// sees the device is no longer connected and records nothing. Nothing here waits on the
    /// connection or raises an event, so the order stays channels lock, then a channel's own.
    /// </remarks>
    internal void ResetPwmEnabled()
    {
        _host.WithChannelsLock(() =>
        {
            foreach (var channel in _host.SnapshotChannels())
            {
                if (channel is DigitalChannel { Mode: DigitalPinMode.Pwm } digitalChannel)
                {
                    digitalChannel.ExitPwm();
                }
            }
        });
    }

    /// <summary>
    /// How long <see cref="ReadPwmEnabledAsync"/> waits for a device that does not answer, which is
    /// what it can add to a connect.
    /// </summary>
    private static readonly TimeSpan PwmStateResponseTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Asks the device on which capable pins PWM runs, in one exchange, and records the answer. Only
    /// capable pins are asked, because firmware reports a pin that refused PWM as running it.
    /// </summary>
    /// <remarks>
    /// Records nothing unless there is one answer for each pin and no error, because an answer does
    /// not say which pin it is for.
    /// </remarks>
    internal async Task ReadPwmEnabledAsync(CancellationToken cancellationToken)
    {
        // The record belongs to the exchange: a command that a caller sends meanwhile is held back
        // until both are done, and is then recorded over it.
        await _host.RunExclusiveAsync(
            async ct =>
            {
                var pins = _host.SnapshotChannels().OfType<DigitalChannel>().Where(pin => pin.IsPwmCapable).ToList();
                if (pins.Count == 0)
                {
                    return;
                }

                var lines = await _host.ExecuteTextCommandAsync(
                    () =>
                    {
                        foreach (var pin in pins)
                        {
                            _host.Send(ScpiMessageProducer.GetPwmChannelEnabled(pin.ChannelNumber));
                        }

                        _host.Send(ScpiMessageProducer.GetSystemError);
                    },
                    responseTimeout: PwmStateResponseTimeout,
                    cancellationToken: ct).ConfigureAwait(false);

                if (ErrorQueueVerdict.Read(lines).IsRefusal)
                {
                    // One entry for each question. They are not for the caller's next command.
                    await _host.DrainErrorQueueAsync(ErrorQueueDrainCap, ct).ConfigureAwait(false);
                    return;
                }

                var answers = lines.Select(line => line.Trim()).Where(line => line is "0" or "1").ToList();
                if (answers.Count != pins.Count)
                {
                    return;
                }

                for (var i = 0; i < pins.Count; i++)
                {
                    RecordPwmEnabled(pins[i], answers[i] == "1");
                }
            },
            cancellationToken).ConfigureAwait(false);

        RaiseStateChanges();
    }

    /// <summary>Records whether PWM runs on a pin. The change is raised by the caller.</summary>
    private void RecordPwmEnabled(DigitalChannel channel, bool enabled) => _host.WithChannelsLock(() =>
    {
        var before = channel.IsPwmEnabled;
        if (!enabled)
        {
            channel.ExitPwm();
        }

        // The link can drop between the send and this record. The state-change hook has then
        // already reset PWM (ResetPwmEnabled, under this same lock); entering PWM now would
        // mark a disconnected device's pin as PWM and keep it so across the reconnect. A
        // status message can have withdrawn the capability too.
        else if (_host.IsConnected && channel.IsPwmCapable)
        {
            channel.EnterPwm();
        }

        var after = channel.IsPwmEnabled;
        if (before != after)
        {
            NoteChange(ChannelStateChangedEventArgs.ForPwmEnabled(channel, after));
        }
    });

    /// <inheritdoc cref="IStreamingDevice.EnableChannel" />
    internal void EnableChannel(IChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        SetChannelsEnabled(new[] { channel }, enabled: true);
    }

    /// <inheritdoc cref="IStreamingDevice.EnableChannels" />
    internal void EnableChannels(IEnumerable<IChannel> channels)
    {
        ArgumentNullException.ThrowIfNull(channels);
        SetChannelsEnabled(channels as IReadOnlyList<IChannel> ?? channels.ToList(), enabled: true);
    }

    /// <inheritdoc cref="IStreamingDevice.DisableChannel" />
    internal void DisableChannel(IChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        SetChannelsEnabled(new[] { channel }, enabled: false);
    }

    /// <inheritdoc cref="IStreamingDevice.DisableAllChannels" />
    internal void DisableAllChannels()
    {
        _host.EnsureConnected();
        EnsureNotStreaming();

        // Push the cleared state for whichever channel types this device actually has.
        ApplyEnabled(_host.SnapshotChannels, enabled: false, all: true);
    }

    /// <inheritdoc cref="IStreamingDevice.SetDioDirection" />
    internal void SetDioDirection(IDigitalChannel channel, ChannelDirection direction)
    {
        // Argument validation precedes the connection (state) check so misuse surfaces
        // the same exception type regardless of connection state.
        ArgumentNullException.ThrowIfNull(channel);

        if (direction != ChannelDirection.Input && direction != ChannelDirection.Output)
        {
            throw new ArgumentOutOfRangeException(nameof(direction), direction, "Direction must be Input or Output.");
        }

        _host.EnsureConnected();

        var pin = EnsureBelongs<DigitalChannel>(channel);

        // The PWM check, the send and the record as one step, so neither a concurrent PWM
        // enable nor a concurrent direction write can land between them (see _commandGate).
        using (EnterCommandGate())
        {
            EnsurePwmNotEnabled(pin);
            SendAndRecordDioDirection(pin, direction);
        }
    }

    private void SendAndRecordDioDirection(DigitalChannel channel, ChannelDirection direction)
    {
        // Send first, then record the new direction, because a status frame can write this same
        // property (#685).
        //
        // Recording first would leave a window between the local write and the wire write in
        // which a status frame the device encoded *before* it applied this command can land
        // and revert Core's view. Ordinarily a later frame would repair that, but this device
        // sends no unsolicited status frames at all — measured on an Nq1 (fw 3.7.2): zero over
        // 10s idle and zero over 10s of streaming, they arrive only as replies to
        // SYSTem:SYSInfoPB?. So there may be no later frame, and Core would report the pin
        // backwards indefinitely while the device sat in the commanded direction.
        //
        // Writing after the send closes that: whatever a concurrent status refresh wrote
        // while the command was in flight, the commanded value has the last word, and it is the
        // value the device is now in. It also means a send that throws leaves Core's view
        // untouched rather than claiming a direction the pin never took — the same principle as
        // the PWM guard above (#449).
        Pin(channel).Direction.Command(direction).Send(
            _host, ScpiMessageProducer.SetDioPortDirection(channel.ChannelNumber, direction));
    }

    /// <inheritdoc cref="IStreamingDevice.SetDioValue" />
    internal void SetDioValue(IDigitalChannel channel, bool value)
    {
        ArgumentNullException.ThrowIfNull(channel);

        _host.EnsureConnected();

        var pin = EnsureBelongs<DigitalChannel>(channel);

        // The PWM check and the send as one step (see _commandGate). Nothing is recorded: the
        // pin's level comes back in the stream as IDigitalChannel.IsHigh (#901).
        lock (_commandGate)
        {
            EnsurePwmNotEnabled(pin);
            new TrackedCommand(static () => { }, turnCame: () => RefuseHeldBackWriteDuringPwm(pin)).Send(
                _host, ScpiMessageProducer.SetDioPortState(channel.ChannelNumber, value));
        }
    }

    /// <summary>
    /// Blocks digital direction/state writes while PWM is active on the channel. The firmware
    /// silently ignores those commands once PWM is running the pin, but Core would otherwise
    /// still mirror the commanded level/direction into local state — telling every caller the
    /// pin is doing something it is not (#449). Symmetric with the capability guard in
    /// <see cref="SetPwmEnabled"/>; the only way past this is <c>SetPwmEnabled(channel, false)</c>.
    /// The check is the channel's <see cref="IDigitalChannel.Mode"/>, the same one the MCP
    /// server makes before it calls in (#945), or the mode it will be in if the write is held back
    /// behind a PWM command.
    /// </summary>
    private void EnsurePwmNotEnabled(DigitalChannel channel)
    {
        if (AheadOfNextSend(Pin(channel).Pwm))
        {
            throw PwmRuns(channel);
        }
    }

    /// <summary>
    /// The same for a write that was held back, when its turn comes. PWM can turn out to run since the
    /// check: the write came while a connect asked the device (<see cref="ReadPwmEnabledAsync"/>), or
    /// a PWM-off ahead of it was dropped.
    /// </summary>
    private void RefuseHeldBackWriteDuringPwm(DigitalChannel channel)
    {
        if (channel.IsPwmEnabled)
        {
            var refusal = PwmRuns(channel);
            _host.ReportHeldBackCommandRefused(refusal);
            throw refusal;
        }
    }

    private static InvalidOperationException PwmRuns(DigitalChannel channel) => new(
        $"Channel {channel.ChannelNumber} has PWM enabled; digital direction/state commands are ignored by the firmware while PWM is running. Disable PWM on this channel first (SetPwmEnabled(channel, false); the MCP server exposes this as the disable_pwm_output tool).");

    /// <inheritdoc cref="IStreamingDevice.SetPwmEnabled" />
    internal void SetPwmEnabled(IDigitalChannel channel, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(channel);

        // Enabling PWM on a non-capable channel must be blocked here: the firmware flags the
        // channel PWM-active before its capability check fails and never rolls that back,
        // leaving the channel dead to digital writes. Disabling is that state's only recovery
        // command, so it is accepted on any digital channel.
        if (enabled && !channel.IsPwmCapable)
        {
            throw new ArgumentException(
                $"Channel {channel.ChannelNumber} does not support PWM. PWM-capable channels: {PwmCapableChannelList}.",
                nameof(channel));
        }

        _host.EnsureConnected();

        var pin = EnsureBelongs<DigitalChannel>(channel);

        // The send and the record as one step, so a concurrent PWM enable or disable cannot send
        // and record between them, and a digital write cannot pass its PWM check in the gap
        // (see _commandGate).
        using (EnterCommandGate())
        {
            // Send first, then record — the rule SetDioDirection sets out above. A send that
            // throws must not leave the channel marked PWM when the pin never went there: Core
            // would then refuse every digital command for it (#945).
            //
            // Disabling PWM leaves the pin high-impedance and the firmware zeroes its stored
            // output value. The stored direction is intentionally left as-is: the firmware keeps
            // it and re-applies it (resuming driving) on the next state or direction write, or on
            // the next streaming tick — verified on hardware.
            Pin(pin).Pwm.Command(enabled).Send(
                _host, ScpiMessageProducer.SetPwmChannelEnabled(channel.ChannelNumber, enabled));
        }
    }

    /// <inheritdoc cref="IStreamingDevice.SetPwmDutyCycle" />
    internal void SetPwmDutyCycle(IDigitalChannel channel, int dutyCyclePercent)
    {
        ArgumentNullException.ThrowIfNull(channel);

        if (!channel.IsPwmCapable)
        {
            throw new ArgumentException(
                $"Channel {channel.ChannelNumber} does not support PWM. PWM-capable channels: {PwmCapableChannelList}.",
                nameof(channel));
        }

        // Duty 0 is rejected rather than forwarded: the firmware stores it but never writes
        // the compare register, so the output keeps toggling at the previous duty while the
        // stored value claims 0. Stopping the output is SetPwmEnabled(channel, false).
        if (dutyCyclePercent is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(
                nameof(dutyCyclePercent), dutyCyclePercent,
                "Duty cycle must be 1-100 percent. To stop the output, use SetPwmEnabled(channel, false).");
        }

        _host.EnsureConnected();

        var pin = EnsureBelongs<DigitalChannel>(channel);

        using (EnterCommandGate())
        {
            // Send first, then record — the rule SetDioDirection sets out above (#945).
            Pin(pin).PwmDutyCycle.Command(dutyCyclePercent).Send(
                _host, ScpiMessageProducer.SetPwmChannelDutyCycle(channel.ChannelNumber, dutyCyclePercent));
        }
    }

    /// <inheritdoc cref="DaqifiStreamingDevice.PwmFrequencyFloorHz" />
    internal int PwmFrequencyFloorHz
    {
        get
        {
            // Below v3.9.0 the document's floor is a fixed 1 Hz the hardware cannot produce, so
            // only a device that passes this gate has one worth reading (#958).
            if (!_host.Supports(DeviceFeature.PwmFrequencyFloor))
            {
                return DaqifiStreamingDevice.MinimumPwmFrequencyHz;
            }

            var document = _host.Metadata.CapabilityDocument;
            if (document is null)
            {
                return DaqifiStreamingDevice.MinimumPwmFrequencyHz;
            }

            // One timer drives every PWM pin, so the firmware states the same floor on each of
            // them. Taking the highest is the safe reading should two ever differ: it is the only
            // value every pin accepts. A value outside the range Core can command at all is not a
            // floor Core can use, so it is skipped rather than trusted.
            int? floor = null;
            foreach (var channel in document.Channels)
            {
                if (channel is { Kind: CapabilityChannelKind.DigitalIo, SupportsPwm: true, PwmMinimumFrequencyHz: { } advertised }
                    && advertised is >= 1 and <= DaqifiStreamingDevice.MaximumPwmFrequencyHz)
                {
                    floor = Math.Max(floor ?? advertised, advertised);
                }
            }

            return floor ?? DaqifiStreamingDevice.MinimumPwmFrequencyHz;
        }
    }

    /// <inheritdoc cref="IStreamingDevice.SetPwmFrequency" />
    internal void SetPwmFrequency(int frequencyHz)
    {
        var floorHz = PwmFrequencyFloorHz;
        if (frequencyHz < floorHz || frequencyHz > DaqifiStreamingDevice.MaximumPwmFrequencyHz)
        {
            throw new ArgumentOutOfRangeException(
                nameof(frequencyHz), frequencyHz,
                $"PWM frequency must be {floorHz}-{DaqifiStreamingDevice.MaximumPwmFrequencyHz} Hz.");
        }

        _host.EnsureConnected();
        var addressedPin = FirstPwmCapablePin();

        // The skip check, the send and the record as one step: a concurrent call recording its
        // frequency between this send and this record would leave the cache naming a frequency
        // the device did not take last, and the skip below would then drop a real change.
        using (EnterCommandGate())
        {
            // Skip the redundant round-trip when the device already has this frequency (from a
            // send earlier this connection). The cache is cleared on disconnect so a fresh
            // connection always sends. PwmFrequencyHz still reflects the commanded value. See #345.
            int? lastSentHz = null;
            _host.WithChannelsLock(() => lastSentHz = _lastSentPwmFrequencyHz);
            if (frequencyHz == lastSentHz)
            {
                return;
            }

            // The SCPI command is addressed to a channel, but the firmware drives all PWM from
            // one shared timer and applies the frequency to every channel. The address is the first
            // pin that can do PWM: pin 0 on every Nyquist, maybe another one on a custom board.
            _pwmFrequency.Command(frequencyHz).Send(
                _host, ScpiMessageProducer.SetPwmChannelFrequency(addressedPin, frequencyHz));

            // The cache may only name a frequency the device is known to have taken last, and
            // the gate orders calls, not deliveries. A send from a flow that does not own a
            // running exclusive operation is parked and replayed when it ends (#342) — after
            // anything the owner sent meanwhile, which went straight out. So while parked sends
            // are waiting, whether this send was one of them or went out ahead of them, the
            // device may end on another frequency: clear the cache, and the next call sends.
            var deliveredInOrder = !_host.HasDeferredSends;

            // The link can also drop between the send and this record, and the state-change hook
            // then clears the cache (ResetSentPwmFrequency, under this same lock). Recording
            // after that would make the first call after the reconnect skip a frequency the
            // device may no longer have — the same reasoning as the PWM enable record (#945).
            _host.WithChannelsLock(() =>
            {
                _lastSentPwmFrequencyHz = deliveredInOrder && _host.IsConnected ? frequencyHz : null;
            });
        }
    }

    /// <summary>The pin that a frequency is sent to. Pin 0 while nothing says which pins the device has.</summary>
    /// <exception cref="InvalidOperationException">The board says that it has no pin that can do PWM.</exception>
    private int FirstPwmCapablePin()
    {
        var pins = _host.SnapshotChannels().OfType<IDigitalChannel>().ToList();

        // A document that lists channels lists all of them (ADR 0004), so one without a digital pin
        // says that the board has none.
        var documentListsNoPin = _host.Metadata.CapabilityDocument is { Channels.Count: > 0 } document
            && document.CountChannels(CapabilityChannelKind.DigitalIo) == 0;
        if (pins.Count == 0 && !documentListsNoPin)
        {
            return 0;
        }

        // A pin that no document describes has the wiring of the Nyquist boards, where pin 0 does PWM.
        return pins.Find(pin => pin.IsPwmCapable)?.ChannelNumber
            ?? throw new InvalidOperationException("No pin of this device supports PWM.");
    }

    /// <summary>
    /// Comma-separated PWM-capable channel numbers for error messages, derived from this
    /// device's channel collection.
    /// </summary>
    private string PwmCapableChannelList
    {
        get
        {
            var capable = new List<int>();
            foreach (var ch in _host.SnapshotChannels())
            {
                if (ch is IDigitalChannel { IsPwmCapable: true })
                {
                    capable.Add(ch.ChannelNumber);
                }
            }
            capable.Sort();
            return capable.Count > 0 ? string.Join(", ", capable) : "none on this device";
        }
    }

    /// <inheritdoc cref="IStreamingDevice.SetAnalogOutput" />
    internal void SetAnalogOutput(IAnalogOutputChannel channel, double voltage)
        => ApplyAnalogOutputs(CheckAnalogOutputWrite(channel, voltage), voltage);

    /// <inheritdoc cref="DaqifiStreamingDevice.StageAnalogOutput" />
    internal void StageAnalogOutput(IAnalogOutputChannel channel, double voltage)
    {
        var output = CheckAnalogOutputWrite(channel, voltage);
        _host.WithChannelsLock(() =>
        {
            // Again, because the connection can have ended since the check. DropStagedVoltages, under
            // this same lock, has then run already.
            _host.EnsureConnected();
            output.Stage(voltage);
        });
    }

    /// <summary>
    /// Forgets every voltage that was staged and not latched. Otherwise the first write to any output
    /// on the next connection would drive the others to what was staged before the outage.
    /// </summary>
    /// <remarks>
    /// Under the channels lock, the lock <see cref="StageAnalogOutput"/> stages under, for the reason
    /// <see cref="ResetPwmEnabled"/> gives.
    /// </remarks>
    internal void DropStagedVoltages()
    {
        _host.WithChannelsLock(() =>
        {
            foreach (var channel in _host.SnapshotChannels())
            {
                (channel as AnalogOutputChannel)?.Unstage();
            }
        });
    }

    /// <summary>
    /// Refuses a voltage or a channel that cannot be written, and returns the channel to write.
    /// </summary>
    private AnalogOutputChannel CheckAnalogOutputWrite(IAnalogOutputChannel channel, double voltage)
    {
        ArgumentNullException.ThrowIfNull(channel);

        // Range-check against the device's own description of the channel before anything
        // reaches the wire.
        if (!channel.IsInRange(voltage))
        {
            throw new ArgumentOutOfRangeException(
                nameof(voltage),
                voltage,
                $"Analog output {channel.ChannelNumber} accepts {channel.MinimumVoltage} to {channel.MaximumVoltage} V"
                + (channel.RangeIsAssumed ? " (assumed; the device stated no range)." : "."));
        }

        _host.EnsureConnected();

        _host.EnsureSupported(DeviceFeature.AnalogOutput);

        return EnsureBelongs<AnalogOutputChannel>(channel);
    }

    /// <inheritdoc cref="DaqifiStreamingDevice.LatchAnalogOutputs" />
    internal void LatchAnalogOutputs()
    {
        _host.EnsureConnected();

        _host.EnsureSupported(DeviceFeature.AnalogOutput);

        ApplyAnalogOutputs();
    }

    /// <summary>
    /// Sends the voltage of every staged channel, and of <paramref name="written"/> when a channel
    /// is written directly, then the latch.
    /// </summary>
    /// <remarks>
    /// The voltages are sent only here because the device has no staged state: released firmware moves
    /// the pin when <c>SOURce:VOLTage:LEVel</c> arrives. A staged voltage is therefore held in
    /// <see cref="AnalogOutputChannel.PendingVoltage"/> until the latch.
    /// </remarks>
    private void ApplyAnalogOutputs(AnalogOutputChannel? written = null, double voltage = 0)
    {
        // One step, so the commands of a concurrent call do not go out in between (see _commandGate).
        using (EnterCommandGate())
        {
            // What went out, which is not what is staged by the time the latch does: it can be held
            // back behind another operation, and a command held back can be dropped.
            var sent = new List<(AnalogOutputChannel Output, double Voltage, AnalogOutputChannel.StagedVoltage? Staged)>();

            // What this call took. A later call does not send it again, and it is staged again if this
            // one's commands do not go out.
            var operation = new object();
            var taken = new List<(AnalogOutputChannel Output, AnalogOutputChannel.StagedVoltage Staged)>();
            try
            {
                foreach (var channel in _host.SnapshotChannels())
                {
                    if (channel is not AnalogOutputChannel output)
                    {
                        continue;
                    }

                    var isWritten = ReferenceEquals(output, written);
                    var staged = output.TakeStaged(operation, replaces: isWritten);
                    if (staged is not null)
                    {
                        taken.Add((output, staged));
                    }

                    if ((isWritten ? voltage : staged?.Voltage) is { } applied)
                    {
                        new TrackedCommand(
                            () => sent.Add((output, applied, staged)),
                            notSent: () =>
                            {
                                if (staged is not null)
                                {
                                    output.GiveBack(staged, operation);
                                }
                            }).Send(_host, ScpiMessageProducer.SetAnalogOutputVoltage(output.ChannelNumber, applied));
                    }
                }

                // Every output that was sent then reflects what the hardware is driving. The subscribers
                // run after that, so none sees some outputs updated and others not, and one that throws
                // cannot leave the rest behind (#1314).
                new TrackedCommand(
                    () =>
                    {
                        var latchedAt = DateTime.Now;
                        _host.WithChannelsLock(() =>
                        {
                            var changes = new List<Action>();
                            foreach (var (output, applied, staged) in sent)
                            {
                                var change = output.Latch(applied, staged, latchedAt);
                                changes.Add(() => output.RaiseSampleReceived(change));
                            }

                            NoteChanges(changes);
                        });

                        RaiseStateChanges();
                    },
                    notSent: GiveAllBack).Send(_host, ScpiMessageProducer.UpdateDacOutputs);
            }
            catch
            {
                GiveAllBack();
                throw;
            }

            void GiveAllBack()
            {
                foreach (var (output, staged) in taken)
                {
                    output.GiveBack(staged, operation);
                }
            }
        }
    }

    /// <inheritdoc cref="DaqifiStreamingDevice.GetAnalogOutputAsync" />
    internal async Task<double> GetAnalogOutputAsync(
        IAnalogOutputChannel channel, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);

        _host.EnsureConnected();

        cancellationToken.ThrowIfCancellationRequested();

        _host.EnsureSupported(DeviceFeature.AnalogOutput);

        var output = EnsureBelongs<AnalogOutputChannel>(channel);
        var channelNumber = channel.ChannelNumber;
        var query = ScpiMessageProducer.GetAnalogOutputVoltage(channelNumber);

        // Whether the device refused the query is read from its error queue, not from the
        // **ERROR line it volunteers today and is dropping (#991, daqifi-nyquist-firmware#1274).
        // The queue is drained first and the drain and the exchange run as one exclusive section,
        // so the entry SYSTem:ERRor? pops is this query's own. The record belongs to that section
        // too: a write from another caller is held back until it ends, and is then recorded over
        // the older value that was read.
        var volts = 0.0;
        await _host.RunExclusiveAsync(
            async ct =>
            {
                await _host.DrainErrorQueueAsync(ErrorQueueDrainCap, ct).ConfigureAwait(false);

                var lines = await _host.ExecuteTextCommandAsync(
                    () =>
                    {
                        _host.Send(query);
                        _host.Send(ScpiMessageProducer.GetSystemError);
                    },
                    responseTimeout: AnalogOutputResponseTimeout,
                    completionTimeout: AnalogOutputCompletionTimeout,
                    cancellationToken: ct).ConfigureAwait(false);

                volts = RecordReadback(output, lines);
            },
            cancellationToken).ConfigureAwait(false);

        RaiseStateChanges();
        return volts;
    }

    /// <summary>
    /// Records the voltage a readback answered, or throws and records nothing when the device refused
    /// it or did not confirm it. The change is raised by the caller.
    /// </summary>
    private double RecordReadback(AnalogOutputChannel output, IReadOnlyList<string> lines)
    {
        var channelNumber = output.ChannelNumber;

        // A refusal wins over any number in the reply: a value printed alongside a queued error
        // is not one the device stands behind.
        var verdict = ErrorQueueVerdict.Read(lines);
        if (verdict.IsRefusal)
        {
            throw new InvalidOperationException(
                $"The device rejected a readback of analog output {channelNumber}: {verdict.ErrorLine}. It answered: {DescribeLines(lines)}");
        }

        // No verdict at all (a reply mangled by stream frames, nothing back, or a verdict that
        // arrived after the exchange ended) leaves it unknown whether the device stands behind any
        // number in the reply, so none is reported or recorded: the channel keeps its last
        // confirmed value.
        if (!verdict.Answered)
        {
            throw new InvalidOperationException(
                $"The device did not confirm its readback of analog output {channelNumber} (no error-queue verdict arrived), "
                + $"so the value is unknown and the channel's recorded voltage is unchanged. It answered: {DescribeLines(lines)}");
        }

        if (LineParsing.TryParseFirst<double>(lines, TryParseReadbackVolts, out var readbackVolts))
        {
            _host.WithChannelsLock(() =>
            {
                var change = output.SetOutputVoltage(readbackVolts, DateTime.Now);
                NoteChanges([() => output.RaiseSampleReceived(change)]);
            });
            return readbackVolts;
        }

        throw new InvalidOperationException(
            $"The device's readback of analog output {channelNumber} was not a voltage. It answered: {DescribeLines(lines)}");
    }

    /// <summary>
    /// Reads an analog-output readback. The device prints volts with a decimal point at a voltage
    /// precision of 1 to 10, and whole millivolts, with none, at precision 0.
    /// </summary>
    private static bool TryParseReadbackVolts(string? line, out double volts)
    {
        var text = line?.Trim();
        if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var millivolts))
        {
            volts = millivolts / 1000.0;
            return true;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out volts)
            && double.IsFinite(volts);
    }

    private static string DescribeLines(IReadOnlyList<string> lines)
        => lines.Count == 0 ? "(nothing)" : string.Join(" | ", lines);

    /// <summary>
    /// Sets the enabled state for a set of channels, then sends one device command per affected
    /// channel type (the ADC enable bitmask for analog, the global DIO enable for digital).
    /// Validation runs before any mutation so an invalid entry leaves device state untouched.
    /// </summary>
    private void SetChannelsEnabled(IReadOnlyList<IChannel> channels, bool enabled)
    {
        _host.EnsureConnected();

        // Validate everything up front so a bad entry can't leave a partially-applied state.
        foreach (var channel in channels)
        {
            if (channel is null)
            {
                throw new ArgumentException("The channel collection contains a null entry.", nameof(channels));
            }

            // An analog output is driven by writing a voltage to it, not by being enabled for
            // acquisition — it appears in neither the ADC enable bitmask nor the DIO enable,
            // so letting it through here would set a flag that no command ever acts on.
            if (channel.Type == ChannelType.AnalogOutput)
            {
                throw new ArgumentException(
                    $"Analog output {channel.ChannelNumber} is not an acquisition channel and cannot be enabled or disabled; write to it with SetAnalogOutput instead.",
                    nameof(channels));
            }

            EnsureChannelBelongs(channel);
        }

        EnsureNotStreaming();

        ApplyEnabled(() => channels, enabled, all: false);
    }

    /// <summary>
    /// Refuses a channel enable or disable while a stream or SD log runs (#1079).
    /// </summary>
    /// <remarks>
    /// The firmware refuses both <c>ENAble:VOLTage:DC</c> and <c>DIO:PORt:ENAble</c> while
    /// streaming: it queues <c>-200</c> and keeps its channel set. Sending the command anyway let
    /// Core record a change the device never made and decode every later frame against the wrong
    /// channel list, so one channel's readings were reported as another's.
    /// </remarks>
    private void EnsureNotStreaming()
    {
        // Judged as of when this caller's command will go out. The flow that owns the device for
        // an operation sends straight away, ahead of anything held back behind it, so what counts
        // is the state on the device now; any other flow's command goes out after what has been
        // recorded, held back or not.
        var acquiring = _host.SendsAreNeverHeldBack ? _host.IsAcquiringOnDevice : _host.IsStreaming;
        if (acquiring)
        {
            throw new InvalidOperationException(
                "Channels cannot be enabled or disabled while the device is streaming or logging to the SD card: the firmware refuses the change. Stop streaming first, change the channels, then start again.");
        }
    }

    /// <summary>
    /// Sends the commands that enable or disable the channels, or that disable everything the device
    /// streams when they are all of them. Each channel type is recorded when its command goes out.
    /// </summary>
    private void ApplyEnabled(Func<IReadOnlyList<IChannel>> getChannels, bool enabled, bool all)
    {
        // A command names every channel of its type, not just the ones this call touches, so working
        // it out and sending it have to be one step: otherwise a concurrent call can work out a newer
        // one and send it first, and this call's older one then lands last (see _commandGate).
        using (EnterCommandGate())
        {
            var channels = getChannels();

            if (ChangeOf(ChannelType.Analog, channels, enabled, all) is { } analogChange)
            {
                _enabledAnalog.Send(
                    _host,
                    AheadOfNextSend(_enabledAnalog),
                    analogChange,
                    analog => ScpiMessageProducer.EnableAdcChannels(AdcEnableMask(analog)));
            }

            if (ChangeOf(ChannelType.Digital, channels, enabled, all) is { } digitalChange)
            {
                _enabledDigital.Send(
                    _host,
                    AheadOfNextSend(_enabledDigital),
                    digitalChange,
                    digital => digital.Count > 0 ? ScpiMessageProducer.EnableDioPorts : ScpiMessageProducer.DisableDioPorts);
            }
        }
    }

    /// <summary>
    /// Sends the enabled channels as they are recorded, for a live start that goes out next.
    /// </summary>
    /// <remarks>
    /// Records nothing, and holds nothing back: the start's turn has come. A digital port that is on
    /// with no digital channel enabled is left on, because its values are not taken for others.
    /// Nothing is sent for the analog inputs of a device that has described none.
    /// </remarks>
    /// <param name="sendNow">Sends without holding back.</param>
    /// <param name="digitalToo">Whether the digital port goes out too.</param>
    internal void SendEnabledChannelsNow(Action<IOutboundMessage<string>> sendNow, bool digitalToo)
    {
        lock (_commandGate)
        {
            if (HasAnalogInputs)
            {
                sendNow(ScpiMessageProducer.EnableAdcChannels(AdcEnableMask(_enabledAnalog.Recorded)));
            }

            if (digitalToo && _enabledDigital.Recorded.Count > 0)
            {
                sendNow(ScpiMessageProducer.EnableDioPorts);
            }
        }
    }

    /// <summary>
    /// Sends the enabled analog inputs again, unless the device has described none.
    /// </summary>
    internal void SendEnabledAnalogChannels()
    {
        using (EnterCommandGate())
        {
            if (HasAnalogInputs)
            {
                _enabledAnalog.Send(
                    _host,
                    AheadOfNextSend(_enabledAnalog),
                    enabled => enabled,
                    analog => ScpiMessageProducer.EnableAdcChannels(AdcEnableMask(analog)));
            }
        }
    }

    private bool HasAnalogInputs => _host.SnapshotChannels().Any(channel => channel.Type == ChannelType.Analog);

    /// <summary>
    /// What enabling or disabling the channels does to the enabled ones of a type; <c>null</c> when
    /// there is nothing to command for that type.
    /// </summary>
    private Func<HashSet<int>, HashSet<int>>? ChangeOf(
        ChannelType type, IReadOnlyList<IChannel> channels, bool enabled, bool all)
    {
        var numbers = channels.Where(channel => channel.Type == type).Select(channel => channel.ChannelNumber).ToHashSet();
        if (numbers.Count == 0)
        {
            return null;
        }

        if (all)
        {
            // Including any a raw mask names that the device has not described yet.
            return _ => [];
        }

        return enabled ? current => [.. current, .. numbers] : current => [.. current.Except(numbers)];
    }

    /// <summary>The ADC enable bitmask for these analog channels.</summary>
    private static uint AdcEnableMask(HashSet<int> channelNumbers)
    {
        var mask = 0u;
        foreach (var channelNumber in channelNumbers)
        {
            if (channelNumber > MaxAdcBitmaskChannel)
            {
                throw new InvalidOperationException(
                    $"Analog channel number {channelNumber} exceeds the maximum ({MaxAdcBitmaskChannel}) that can be encoded in the ADC enable bitmask.");
            }

            mask |= 1u << channelNumber;
        }

        return mask;
    }

    /// <summary>
    /// Throws when the supplied channel is not part of this device's populated channel collection,
    /// which would mean mutating it could not affect the device-level enable state.
    /// </summary>
    private void EnsureChannelBelongs(IChannel channel)
    {
        if (!_host.SnapshotChannels().Contains(channel))
        {
            throw new ArgumentException("The specified channel does not belong to this device.", nameof(channel));
        }
    }

    /// <summary>
    /// The same, for a channel of one kind. A device only holds Core's own channel types, so one
    /// that belongs to it is one of those.
    /// </summary>
    private T EnsureBelongs<T>(IChannel channel)
        where T : class, IChannel
    {
        EnsureChannelBelongs(channel);
        return channel as T
            ?? throw new ArgumentException("The specified channel does not belong to this device.", nameof(channel));
    }
}
