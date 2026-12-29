using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// The device-administration half of <see cref="IStreamingDevice"/> — reboot, the ADC
/// calibration banks, voltage-precision persistence, the friendly-name write, and the identify
/// LED flash — extracted from <see cref="DaqifiStreamingDevice"/> (#344) so the device delegates
/// rather than hosts it.
/// </summary>
/// <remarks>
/// <para>
/// They are grouped here because none of them touches the channel collection, the streaming
/// session, or any device state — the two exceptions being <see cref="Reboot"/>'s local teardown
/// and <see cref="SetFriendlyNameAsync"/>'s metadata write, both of which go back
/// through the host rather than being done here. <see cref="GetIdentifyAsync"/> is the one query:
/// it reads a single <c>1</c>/<c>0</c> back in a text exchange, and the device's verdict on it from
/// the error queue.
/// </para>
/// <para>
/// The calibration, voltage-precision and friendly-name commands are confirming: each sends its
/// primitive and then reads the device's SCPI error queue so a refusal cannot pass for a success (see
/// <see cref="SendConfirmedAsync"/>). The others are fire-and-forget.
/// </para>
/// <para>
/// Everything reaches the device through <see cref="IDeviceOperationHost"/>, so each command
/// still passes through the device's own virtual <c>Send</c> and any subclass override of it.
/// </para>
/// </remarks>
internal sealed class DeviceAdministrationOperations
{
    private readonly IDeviceOperationHost _host;

    internal DeviceAdministrationOperations(IDeviceOperationHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    /// <inheritdoc cref="DaqifiStreamingDevice.SetFriendlyNameAsync(string, CancellationToken)" />
    internal async Task SetFriendlyNameAsync(string name, CancellationToken cancellationToken = default)
    {
        if (name is null)
        {
            throw new ArgumentNullException(nameof(name));
        }

        if (!ScpiMessageProducer.IsFriendlyNameValid(name))
        {
            throw new ArgumentException(
                $"Device name must be 1-{ScpiMessageProducer.MaximumFriendlyNameLength} printable ASCII characters and cannot contain '\"' or '\\'.",
                nameof(name));
        }

        _host.EnsureConnected(cancellationToken);
        var setName = ScpiMessageProducer.SetDeviceName(name);
        await _host.RunExclusiveAsync(
            async ct =>
            {
                // In here, no start of another caller can come before the exchanges. They would lose
                // samples of a stream, and the firmware refuses the name then anyway.
                if (_host.IsAcquiringOnDevice)
                {
                    throw new InvalidOperationException(
                        "The device cannot be renamed while it streams or logs to the SD card. Stop first, then rename it.");
                }

                // An older entry in the queue would be taken for the verdict on the name.
                if (!await _host.DrainErrorQueueToEmptyAsync(ErrorQueueDrainCap, ct).ConfigureAwait(false))
                {
                    throw DeviceCommandFailedException.NotSent(
                        setName.Data,
                        new InvalidOperationException(
                            "The device did not answer when it was asked for older errors, so its answer could not have been told from an older one."));
                }

                // Each command has its own verdict, so a refused name is not followed by a save.
                await SendEachConfirmedAsync([setName, ScpiMessageProducer.SaveDeviceName], ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        // The device does not send the new name until its next status message.
        _host.UpdateMetadata(metadata => metadata with { FriendlyName = name });
    }

    /// <inheritdoc cref="DaqifiStreamingDevice.SetIdentifyAsync(bool, CancellationToken)" />
    internal Task SetIdentifyAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        _host.EnsureConnected(cancellationToken);
        _host.EnsureSupported(DeviceFeature.Identify);

        _host.Send(ScpiMessageProducer.SetIdentify(enabled));

        return Task.CompletedTask;
    }

    /// <inheritdoc cref="DaqifiStreamingDevice.GetIdentifyAsync(CancellationToken)" />
    internal async Task<bool> GetIdentifyAsync(CancellationToken cancellationToken = default)
    {
        _host.EnsureConnected(cancellationToken);
        _host.EnsureSupported(DeviceFeature.Identify);

        // Whether the device refused the query is read from its error queue, not from the
        // **ERROR line it volunteers today and is dropping (#991, #1146,
        // daqifi-nyquist-firmware#1274). The queue is drained first and the drain and the exchange
        // run as one exclusive section, so the entry SYSTem:ERRor? pops is this query's own, as
        // long as the drain actually read the queue down to empty.
        //
        // When the drain stops before the queue is empty (a lost reply, or the cap), a refusal the
        // query pops may be an older entry or this query's own, and nothing in the reply tells the
        // two apart. The query only reads a flag, so it is repeated after a fresh drain, a bounded
        // number of times; if every attempt is ambiguous, the outcome is reported as unconfirmed
        // rather than guessed either way (Codex review on #1163).
        IReadOnlyList<string> lines = Array.Empty<string>();
        ErrorQueueVerdict verdict = default;
        var answered = false;
        var isIdentifying = false;
        for (var attempt = 1; ; attempt++)
        {
            var queueEmptied = false;
            await _host.RunExclusiveAsync(
                async ct =>
                {
                    queueEmptied = await _host.DrainErrorQueueToEmptyAsync(ErrorQueueDrainCap, ct).ConfigureAwait(false);

                    lines = await _host.ExecuteTextCommandAsync(
                        () =>
                        {
                            _host.Send(ScpiMessageProducer.GetIdentify);
                            _host.Send(ScpiMessageProducer.GetSystemError);
                        },
                        responseTimeout: IdentifyQueryResponseTimeout,
                        completionTimeout: ConfirmationCompletionTimeout,
                        cancellationToken: ct).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);

            // The firmware answers exactly 1 or 0 (SCPI_GetIdentify). Anything else — a number out
            // of that range included — is not an answer to this query, so it is not read as one.
            answered = LineParsing.TryParseFirst<bool>(lines, static (string? line, out bool identifying) =>
                {
                    switch (line?.Trim())
                    {
                        case "1":
                            identifying = true;
                            return true;
                        case "0":
                            identifying = false;
                            return true;
                        default:
                            identifying = false;
                            return false;
                    }
                },
                out isIdentifying);

            verdict = ErrorQueueVerdict.Read(lines);
            var attributable = queueEmptied
                || !verdict.IsRefusal
                || !ScpiResponseClassifier.IsSystemErrorReplyLine(verdict.ErrorLine!);
            if (attributable)
            {
                break;
            }

            if (attempt >= IdentifyAttributionAttempts)
            {
                throw new InvalidOperationException(
                    $"The error queue still held older entries after {IdentifyAttributionAttempts} attempts, so {verdict.ErrorLine} "
                    + $"cannot be attributed to the identify query, and its answer is unconfirmed. It answered: {DescribeLines(lines)}");
            }
        }

        if (verdict.IsRefusal)
        {
        // -113 "Undefined header" means the firmware does not know the command at all, whatever
            // version it reported. The device's answer is authoritative (ADR 0001), so this is the
            // typed feature-gating exception rather than a generic rejection — the same backstop
            // SdCardOperations applies to the storage query.
            if (verdict.ErrorCode == ScpiErrorCodeUndefinedHeader)
            {
                throw _host.CreateFeatureNotSupportedException(DeviceFeature.Identify, lines);
            }

            throw new InvalidOperationException(
                $"The device rejected the identify query: {verdict.ErrorLine}. It answered: {DescribeLines(lines)}");
        }

        // No verdict at all leaves the 1/0 as the only evidence, so an unanswered queue read is
        // not an error here.
        if (answered)
        {
            return isIdentifying;
        }

        throw new InvalidOperationException(
            $"The device's answer to the identify query was not 1 or 0. It answered: {DescribeLines(lines)}");
    }

    /// <summary>
    /// How long to wait for the answer to <c>SYSTem:IDENtify?</c>. The firmware reads a flag held
    /// in RAM, so this only needs to cover the round trip.
    /// </summary>
    private static readonly TimeSpan IdentifyQueryResponseTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How many times the identify query is run when each drain stops before the queue is empty.
    /// The query is read-only, so repeating it is safe.
    /// </summary>
    private const int IdentifyAttributionAttempts = 3;

    /// <summary>
    /// libscpi's <c>SCPI_ERROR_UNDEFINED_HEADER</c>: the firmware's reply to a command it does not
    /// recognize, the wire-level signal behind the <see cref="FeatureNotSupportedException"/>
    /// backstop (ADR 0001).
    /// </summary>
    private const int ScpiErrorCodeUndefinedHeader = -113;

    private static string DescribeLines(IReadOnlyList<string> lines)
        => lines.Count == 0 ? "(nothing)" : string.Join(" | ", lines);

    /// <inheritdoc cref="IStreamingDevice.Reboot" />
    /// <param name="busyWait">How long to wait for another caller's exclusive operation to end.</param>
    internal void Reboot(TimeSpan busyWait)
    {
        _host.EnsureConnected();

        // Exclusive, because a send behind another operation is only held back, and the disconnect
        // below drops what is held back: the device would never see the reboot.
        using (var busy = new CancellationTokenSource(busyWait))
        {
            try
            {
                _host.RunExclusiveAsync(
                    _ =>
                    {
                        SendReboot();
                        return Task.CompletedTask;
                    },
                    busy.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException ex) when (busy.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"The device was not rebooted: another operation still had it after {busyWait.TotalSeconds:0.#} s. "
                    + "The connection is still open.",
                    ex);
            }
        }

        // The device drops its link while restarting, so tear down the local
        // connection rather than leaving a stale one that reports Connected.
        _host.Disconnect();
    }

    private void SendReboot()
    {
        // Firmware 3.10.0 and newer refuses the reboot during a stream, and says so only in the
        // error queue, which nothing reads after the disconnect.
        if (_host.IsStreaming)
        {
            _host.Send(ScpiMessageProducer.StopStreaming);
        }

        _host.Send(ScpiMessageProducer.RebootDevice);
    }

    #region Confirming commands

    /// <inheritdoc cref="IConfirmingDeviceAdministration.SaveAdcCalibrationAsync" />
    internal Task SaveAdcCalibrationAsync(CancellationToken cancellationToken = default)
        => SendConfirmedAsync(ScpiMessageProducer.SaveAdcCalibration, cancellationToken);

    /// <inheritdoc cref="IConfirmingDeviceAdministration.LoadAdcCalibrationAsync" />
    internal Task LoadAdcCalibrationAsync(CancellationToken cancellationToken = default)
        => SendConfirmedAsync(ScpiMessageProducer.LoadAdcCalibration, cancellationToken);

    /// <inheritdoc cref="IConfirmingDeviceAdministration.SetAdcCalibrationSlopeAsync" />
    internal Task SetAdcCalibrationSlopeAsync(int channelNumber, double slope, CancellationToken cancellationToken = default)
    {
        ValidateChannelNumber(channelNumber);

        return SendConfirmedAsync(ScpiMessageProducer.SetAdcCalibrationSlope(channelNumber, slope), cancellationToken);
    }

    /// <inheritdoc cref="IConfirmingDeviceAdministration.SetAdcCalibrationOffsetAsync" />
    internal Task SetAdcCalibrationOffsetAsync(int channelNumber, double offset, CancellationToken cancellationToken = default)
    {
        ValidateChannelNumber(channelNumber);

        return SendConfirmedAsync(ScpiMessageProducer.SetAdcCalibrationOffset(channelNumber, offset), cancellationToken);
    }

    /// <inheritdoc cref="IConfirmingDeviceAdministration.SaveFactoryAdcCalibrationAsync" />
    internal Task SaveFactoryAdcCalibrationAsync(CancellationToken cancellationToken = default)
        => SendConfirmedAsync(ScpiMessageProducer.SaveFactoryAdcCalibration, cancellationToken);

    /// <inheritdoc cref="IConfirmingDeviceAdministration.LoadFactoryAdcCalibrationAsync" />
    internal Task LoadFactoryAdcCalibrationAsync(CancellationToken cancellationToken = default)
        => SendConfirmedAsync(ScpiMessageProducer.LoadFactoryAdcCalibration, cancellationToken);

    /// <inheritdoc cref="IConfirmingDeviceAdministration.UseAdcCalibrationAsync" />
    internal Task UseAdcCalibrationAsync(AdcCalibrationBank bank, CancellationToken cancellationToken = default)
    {
        ValidateBank(bank);

        return SendConfirmedAsync(ScpiMessageProducer.UseAdcCalibration(bank), cancellationToken);
    }

    /// <inheritdoc cref="IConfirmingDeviceAdministration.SaveVoltagePrecisionAsync" />
    internal Task SaveVoltagePrecisionAsync(CancellationToken cancellationToken = default)
        => SendConfirmedAsync(ScpiMessageProducer.SaveVoltagePrecision, cancellationToken);

    /// <inheritdoc cref="IConfirmingDeviceAdministration.LoadVoltagePrecisionAsync" />
    internal Task LoadVoltagePrecisionAsync(CancellationToken cancellationToken = default)
        => SendConfirmedAsync(ScpiMessageProducer.LoadVoltagePrecision, cancellationToken);

    /// <summary>
    /// Sends one administration command and reads the device's verdict on it, throwing
    /// <see cref="DeviceCommandFailedException"/> unless the device confirms it accepted the
    /// command.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two steps, and the first is what makes the second mean anything. The device's SCPI error
    /// queue is FIFO and can already hold entries left by earlier commands or by the connect
    /// sequence, so a single <c>SYSTem:ERRor?</c> after the command could just as easily pop
    /// somebody else's failure — the same trap documented on the SD listing's terminator, which
    /// is why that one is read as a liveness marker and never classified. Draining the queue
    /// first removes the ambiguity: the entry popped afterwards is this command's own, or the
    /// queue is clean and the command was accepted.
    /// </para>
    /// <para>
    /// The command and its <c>SYSTem:ERRor?</c> query go out in one text exchange, so no other
    /// exchange can interleave between them. The drain necessarily runs in exchanges of its own
    /// beforehand, so the drain and the verdict together run under
    /// <see cref="IDeviceOperationHost.RunExclusiveAsync"/>: another thread's command — a rejected
    /// fire-and-forget send whose error would otherwise be popped here and reported against this
    /// one — waits until the verdict has been read.
    /// </para>
    /// <para>
    /// The connection and cancellation check runs before the exclusive wait, and every caller
    /// validates its arguments and builds <paramref name="command"/> before calling this, so a
    /// bad argument, a disconnected device or a pre-cancelled token is reported straight away
    /// rather than after waiting behind another caller's operation.
    /// </para>
    /// <para>
    /// Side effect worth knowing about: the drain discards whatever the queue held. A caller who
    /// wants those entries should read them with
    /// <see cref="DaqifiDevice.DrainErrorQueueAsync"/> before calling this.
    /// </para>
    /// </remarks>
    private async Task SendConfirmedAsync(IOutboundMessage<string> command, CancellationToken cancellationToken)
    {
        _host.EnsureConnected(cancellationToken);

        await _host.RunExclusiveAsync(
            async ct =>
            {
                await _host.DrainErrorQueueAsync(ErrorQueueDrainCap, ct).ConfigureAwait(false);
                await SendEachConfirmedAsync([command], ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends each command only after the device accepted the one before it. The caller holds the device
    /// and drained the queue. One drain is enough: an accepted command leaves the queue as empty as it
    /// found it.
    /// </summary>
    private async Task SendEachConfirmedAsync(
        IReadOnlyList<IOutboundMessage<string>> commands,
        CancellationToken cancellationToken)
    {
        foreach (var command in commands)
        {
            var lines = await _host.ExecuteTextCommandAsync(
                () =>
                {
                    _host.Send(command);
                    _host.Send(ScpiMessageProducer.GetSystemError);
                },
                responseTimeout: ConfirmationResponseTimeout,
                completionTimeout: ConfirmationCompletionTimeout,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            ThrowIfNotAccepted(command.Data, lines);
        }
    }

    /// <summary>
    /// Reads the device's verdict out of a confirming exchange's response and throws unless it is
    /// an accepted command.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The reading itself is <see cref="ErrorQueueVerdict"/>'s, shared with every other operation
    /// that confirms a command through the error queue (#991, #1146). Three outcomes, and only one
    /// of them returns: a refusal, an accepted command, and no verdict at all, which means the
    /// command's outcome is simply unknown — not a success, and not reported as one.
    /// </para>
    /// <para>
    /// A code is only ever reported when one was actually parsed <i>and</i> is non-zero, which is
    /// what makes <see cref="DeviceCommandFailedException.ErrorCode"/> safe to branch on: an
    /// <c>ERROR</c> line carrying no readable code is a refusal whose code is unknown, so it takes
    /// the null-code path rather than being reported under the one value SCPI reserves for
    /// "no error".
    /// </para>
    /// </remarks>
    private static void ThrowIfNotAccepted(string command, IReadOnlyList<string> lines)
    {
        var verdict = ErrorQueueVerdict.Read(lines);
        if (!verdict.Answered)
        {
            throw new DeviceCommandFailedException(command);
        }

        if (verdict.IsRefusal)
        {
            throw verdict.ErrorCode is { } code
                ? new DeviceCommandFailedException(command, code, verdict.ErrorLine!)
                : new DeviceCommandFailedException(command, verdict.ErrorLine!);
        }
    }

    /// <summary>
    /// Cap on the pre-send drain. Far smaller than
    /// <see cref="DaqifiDevice.DrainErrorQueueAsync"/>'s own default because each iteration is a
    /// full text exchange and a healthy device converges on the first one; a queue deeper than
    /// this is a device with bigger problems than the command about to be sent, and the
    /// confirmation below will say so rather than wait it out.
    /// </summary>
    private const int ErrorQueueDrainCap = 16;

    /// <summary>
    /// Time allowed for the first line of a confirming exchange's response. Generous because the
    /// commands being confirmed include NVM writes (<c>SAVEcal</c>, <c>SAVEFcal</c>,
    /// <c>VOLTage:SAVE</c>), which the device does not answer until the write is done.
    /// </summary>
    private static readonly TimeSpan ConfirmationResponseTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Inactivity window that ends a confirming exchange, in milliseconds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Deliberately longer than the 250ms default, and set for the same reason the SD listing
    /// raises its own (<c>SdListCompletionTimeout</c>): both exchanges are only complete once
    /// a trailing <c>SYSTem:ERRor?</c> reply has been seen, and the exchange switches from
    /// <see cref="ConfirmationResponseTimeout"/> to this window as soon as <i>any</i> line
    /// arrives. On a device that echoes commands, that first line is the echo, so this window — not
    /// the response timeout — is what has to cover the gap between the echo and the verdict. With
    /// the 250ms default, a merely-slow verdict would read as a missing one and fail a command the
    /// device had accepted.
    /// </para>
    /// <para>
    /// It does not have to cover an NVM write on its own: a device that says nothing until the
    /// write finishes is still in the first phase, which
    /// <see cref="ConfirmationResponseTimeout"/> covers. Should a device ever both echo and then
    /// take longer than this to answer, the result is a spurious "not confirmed" — loud and
    /// retryable, which is the failure direction this whole surface is built to prefer over a
    /// silent false success.
    /// </para>
    /// <para>
    /// <b>Measured on the bench Nyquist (fw 3.7.2, USB CDC):</b> this firmware does <i>not</i> echo
    /// commands, and every line it has to say arrives within ~20 ms of the first — a refusal's two
    /// lines land essentially together. So on that path the window is pure trailing latency and
    /// 250 ms would have sufficed. It is kept at 1000 ms as headroom for the cases the bench could
    /// not cover: WiFi, whose gaps are the documented reason the SD listing raised its own window,
    /// and the NVM writers (<c>SAVEcal</c> and friends), which are destructive to a calibrated
    /// unit and so were never sent. Tightening this is a reasonable future change once one of
    /// those has evidence behind it — the cost it buys is quantified on
    /// <see cref="IConfirmingDeviceAdministration"/>.
    /// </para>
    /// </remarks>
    private static readonly TimeSpan ConfirmationCompletionTimeout = TimeSpan.FromSeconds(1);

    #endregion

    private static void ValidateChannelNumber(int channelNumber)
    {
        if (channelNumber < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(channelNumber), channelNumber, "Channel number cannot be negative.");
        }
    }

    private static void ValidateBank(AdcCalibrationBank bank)
    {
        if (!Enum.IsDefined(bank))
        {
            throw new ArgumentOutOfRangeException(nameof(bank), bank, "Calibration bank must be Factory or User.");
        }
    }
}
