using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// The implementation of <see cref="IPulseMeasurement"/>. It holds no state: the board owns its counters,
/// and another program or a restart can end one, so each read asks the board.
/// </summary>
internal sealed class PulseMeasurementOperations
{
    /// <summary>
    /// The shortest time the board waits for a signal: 5 s, and half of that again for the first edge,
    /// which it throws away (firmware <c>UserIC.c</c>, <c>ic_Run</c>).
    /// </summary>
    private static readonly TimeSpan ShortestSignalWait = TimeSpan.FromSeconds(7.5);

    /// <summary>What the board's wait for a signal is, in gates, once that is longer.</summary>
    private const double SignalWaitInGates = 4.5;

    /// <summary>The longest gate the board takes. It shortens a longer one without saying so.</summary>
    private static readonly TimeSpan MaximumGate = TimeSpan.FromSeconds(60);

    /// <summary>Time for the round trip, on top of what the board needs.</summary>
    private static readonly TimeSpan ReplyMargin = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The quiet time that ends an exchange whose last reply is the verdict of the error queue. The same
    /// as for the other confirmed commands.
    /// </summary>
    private static readonly TimeSpan VerdictCompletionTimeout = TimeSpan.FromSeconds(1);

    /// <summary>Cap on the error-queue drain before a command. A healthy board needs one read.</summary>
    private const int ErrorQueueDrainCap = 16;

    /// <summary>libscpi's <c>SCPI_ERROR_UNDEFINED_HEADER</c>: the firmware does not know the command.</summary>
    private const int UndefinedHeader = -113;

    // The board gives -200 for every refusal, and the reason only in its log.
    private const string WhyNotCounted =
        "Possible reasons: the terminal cannot count (current boards count on DIO 0, 3, 11 and 12), its counter is in "
        + "use on the other terminal of the pair (0 and 11, 3 and 12), the terminal runs PWM or has another use, or "
        + "another program streams.";

    private const string WhyNotReset = "Most likely no counter runs on this terminal.";

    private const string WhyNotMeasured =
        "Possible reasons: there is no signal, or it is too slow or too fast (about 0.4 Hz to 100 kHz); the terminal "
        + "cannot measure (current boards measure on DIO 0, 2 to 7, 11, 12, 14 and 15); it runs PWM, counts pulses or has "
        + "another use; or another program streams or measures.";

    private readonly IDeviceOperationHost _host;

    /// <summary>
    /// Cancelled when the connection ends, and then replaced for the next one. Never disposed: it has
    /// no timer.
    /// </summary>
    private CancellationTokenSource _connectionEnds = new();

    internal PulseMeasurementOperations(IDeviceOperationHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    /// <summary>
    /// Ends the wait of a measurement whose answer cannot come any more, or is not waited for because the
    /// device is being disconnected. It can be minutes long.
    /// </summary>
    internal void OnConnectionEnding()
    {
        // Asynchronously, because this runs inside the device's state change.
        _ = Interlocked.Exchange(ref _connectionEnds, new CancellationTokenSource()).CancelAsync();
    }

    /// <inheritdoc cref="IPulseMeasurement.StartPulseCounterAsync"/>
    internal Task StartCounterAsync(IDigitalChannel channel, CancellationToken cancellationToken)
        => CommandAsync(channel, number => ScpiMessageProducer.SetPulseCounterEnabled(number, true), WhyNotCounted, cancellationToken);

    /// <inheritdoc cref="IPulseMeasurement.StopPulseCounterAsync"/>
    internal Task StopCounterAsync(IDigitalChannel channel, CancellationToken cancellationToken)
        => CommandAsync(channel, number => ScpiMessageProducer.SetPulseCounterEnabled(number, false), WhyNotCounted, cancellationToken);

    /// <inheritdoc cref="IPulseMeasurement.ResetPulseCountAsync"/>
    internal Task ResetCountAsync(IDigitalChannel channel, CancellationToken cancellationToken)
        => CommandAsync(channel, ScpiMessageProducer.ClearPulseCount, WhyNotReset, cancellationToken);

    /// <inheritdoc cref="IPulseMeasurement.GetPulseCountAsync"/>
    internal async Task<long?> GetCountAsync(IDigitalChannel channel, CancellationToken cancellationToken)
    {
        var number = Check(channel, cancellationToken);

        // The board answers 0 for a terminal that does not count, so it is asked for both.
        IOutboundMessage<string>[] questions =
            [ScpiMessageProducer.GetPulseCounterEnabled(number), ScpiMessageProducer.GetPulseCount(number)];
        long? count = null;
        await _host.RunExclusiveAsync(
            async ct =>
            {
                EnsureNotAcquiring();

                // A program can ask often, so the error queue is only read when the answers are missing.
                var lines = await _host.ExecuteTextCommandAsync(() => SendAll(questions), cancellationToken: ct).ConfigureAwait(false);
                if (!TryReadCount(lines, out count))
                {
                    lines = await ExchangeAsync(questions, ReplyMargin, WhyNotCounted, ct, ct).ConfigureAwait(false);
                    if (!TryReadCount(lines, out count))
                    {
                        throw Unreadable(questions[^1], lines);
                    }
                }
            },
            cancellationToken).ConfigureAwait(false);
        return count;
    }

    /// <inheritdoc cref="IPulseMeasurement.MeasureFrequencyHzAsync"/>
    internal Task<double> MeasureFrequencyAsync(IDigitalChannel channel, TimeSpan? gate, CancellationToken cancellationToken)
    {
        if (gate is { } asked && (asked < TimeSpan.FromMilliseconds(1) || asked > MaximumGate))
        {
            throw new ArgumentOutOfRangeException(nameof(gate), gate, "The gate must be 1 ms to 60 s.");
        }

        int? gateMs = gate is { } value ? (int)Math.Round(value.TotalMilliseconds) : null;
        var gateWait = TimeSpan.FromMilliseconds((gateMs ?? 0) * SignalWaitInGates);
        return MeasureAsync(
            channel,
            number => ScpiMessageProducer.MeasureFrequency(number, gateMs),
            gateWait > ShortestSignalWait ? gateWait : ShortestSignalWait,
            cancellationToken);
    }

    /// <inheritdoc cref="IPulseMeasurement.MeasurePeriodMicrosecondsAsync"/>
    internal Task<double> MeasurePeriodAsync(IDigitalChannel channel, CancellationToken cancellationToken)
        => MeasureAsync(channel, ScpiMessageProducer.MeasurePeriod, ShortestSignalWait, cancellationToken);

    /// <inheritdoc cref="IPulseMeasurement.MeasurePulseWidthMicrosecondsAsync"/>
    internal Task<double> MeasurePulseWidthAsync(IDigitalChannel channel, bool high, CancellationToken cancellationToken)
        => MeasureAsync(channel, number => ScpiMessageProducer.MeasurePulseWidth(number, high), ShortestSignalWait, cancellationToken);

    /// <inheritdoc cref="IPulseMeasurement.MeasureDutyCyclePercentAsync"/>
    internal Task<double> MeasureDutyCycleAsync(IDigitalChannel channel, CancellationToken cancellationToken)
        => MeasureAsync(channel, ScpiMessageProducer.MeasureDutyCycle, ShortestSignalWait, cancellationToken);

    private async Task CommandAsync(
        IDigitalChannel channel,
        Func<int, IOutboundMessage<string>> command,
        string whyRefused,
        CancellationToken cancellationToken)
    {
        var message = command(Check(channel, cancellationToken));
        await _host.RunExclusiveAsync(
            async ct =>
            {
                EnsureNotAcquiring();
                await ExchangeAsync([message], ReplyMargin, whyRefused, ct, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<double> MeasureAsync(
        IDigitalChannel channel,
        Func<int, IOutboundMessage<string>> question,
        TimeSpan signalWait,
        CancellationToken cancellationToken)
    {
        // Read ahead of the check, so that it belongs to the connection that was checked or to an older one.
        var connectionEnds = Volatile.Read(ref _connectionEnds).Token;
        var message = question(Check(channel, cancellationToken));
        var measured = 0.0;
        await _host.RunExclusiveAsync(
            async ct =>
            {
                EnsureNotAcquiring();

                // The caller cannot cancel it once it is sent: the board answers seconds later, and the
                // next exchange could take that for its own answer. After a disconnect there is none.
                IReadOnlyList<string> lines;
                try
                {
                    lines = await ExchangeAsync(
                        [message], signalWait + ReplyMargin, WhyNotMeasured, ct, connectionEnds).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (connectionEnds.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    throw new DeviceNotConnectedException(
                        "The connection to the device ended before the measurement did.", ex);
                }

                var answers = Answers(lines);
                if (answers.Count != 1
                    || !double.TryParse(answers[0], NumberStyles.Float, CultureInfo.InvariantCulture, out measured)
                    || !double.IsFinite(measured))
                {
                    throw Unreadable(message, lines);
                }
            },
            cancellationToken).ConfigureAwait(false);
        return measured;
    }

    /// <summary>
    /// Sends commands and reads the board's verdict on them, and throws unless it took them. Runs inside
    /// the caller's exclusive section.
    /// </summary>
    /// <param name="commands">The commands. A refusal is reported for the last one.</param>
    /// <param name="responseTimeout">How long the board can take for its first reply.</param>
    /// <param name="whyRefused">The likely reasons for a refusal, for the message.</param>
    /// <param name="cancellationToken">
    /// The caller's. It cancels at once until the commands are sent, and after that once the replies are in.
    /// </param>
    /// <param name="replyWait">Cancels the wait for the replies.</param>
    private async Task<IReadOnlyList<string>> ExchangeAsync(
        IReadOnlyList<IOutboundMessage<string>> commands,
        TimeSpan responseTimeout,
        string whyRefused,
        CancellationToken cancellationToken,
        CancellationToken replyWait)
    {
        var command = commands[^1].Data;

        // An older entry in the queue would be taken for the verdict on this command.
        if (!await _host.DrainErrorQueueToEmptyAsync(ErrorQueueDrainCap, cancellationToken).ConfigureAwait(false))
        {
            throw DeviceCommandFailedException.NotSent(
                command,
                new InvalidOperationException(
                    "The device did not answer when it was asked for older errors, so its answer could not have been told from an older one."));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var lines = await _host.ExecuteTextCommandAsync(
            () => SendAll([.. commands, ScpiMessageProducer.GetSystemError]),
            responseTimeout,
            VerdictCompletionTimeout,
            cancellationToken: replyWait).ConfigureAwait(false);

        // Ahead of the verdict: a caller that gave up is not told that the board refused.
        cancellationToken.ThrowIfCancellationRequested();

        var verdict = ErrorQueueVerdict.Read(lines);
        if (verdict.ErrorCode == UndefinedHeader)
        {
            throw _host.CreateFeatureNotSupportedException(DeviceFeature.PulseMeasurement, lines);
        }

        if (verdict.IsRefusal)
        {
            throw DeviceCommandFailedException.Refused(command, verdict.ErrorCode, verdict.ErrorLine!, whyRefused);
        }

        return verdict.Answered ? lines : throw Unreadable(commands[^1], lines);
    }

    private void SendAll(IEnumerable<IOutboundMessage<string>> messages)
    {
        foreach (var message in messages)
        {
            _host.Send(message);
        }
    }

    private int Check(IDigitalChannel channel, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(channel);
        _host.EnsureConnected(cancellationToken);
        if (!_host.SnapshotChannels().Contains(channel))
        {
            throw new ArgumentException("The specified channel does not belong to this device.", nameof(channel));
        }

        _host.EnsureSupported(DeviceFeature.PulseMeasurement);
        return channel.ChannelNumber;
    }

    /// <summary>
    /// Refuses while this connection acquires. Asked inside the exclusive section, where no other caller's
    /// start can go out before the exchange.
    /// </summary>
    private void EnsureNotAcquiring()
    {
        if (_host.IsAcquiringOnDevice)
        {
            throw new InvalidOperationException(
                "Pulses cannot be counted or measured with a command while the device streams or logs to the SD card. "
                + "A counter that already runs goes on. Stop first, then read it.");
        }
    }

    private static bool TryReadCount(IReadOnlyList<string> lines, out long? count)
    {
        count = null;

        // Exactly the two answers. One more is an older reply, and nothing says which one that is.
        var answers = Answers(lines);
        if (answers.Count != 2
            || answers[0] is not ("0" or "1")
            || !long.TryParse(answers[1], NumberStyles.None, CultureInfo.InvariantCulture, out var counted))
        {
            return false;
        }

        count = answers[0] == "1" ? counted : null;
        return true;
    }

    /// <summary>The replies that are not about an error.</summary>
    private static List<string> Answers(IReadOnlyList<string> lines) =>
    [
        .. lines.Select(line => line.Trim()).Where(line =>
            line.Length > 0
            && !ScpiResponseClassifier.IsSystemErrorReplyLine(line)
            && !ScpiResponseClassifier.IsScpiErrorLine(line)),
    ];

    private static DeviceCommandFailedException Unreadable(IOutboundMessage<string> command, IReadOnlyList<string> lines)
        => DeviceCommandFailedException.Unconfirmed(command.Data, lines.Count == 0 ? null : string.Join(" | ", lines));
}
