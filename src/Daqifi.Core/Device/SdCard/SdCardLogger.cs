using Daqifi.Core.Channel;
using Daqifi.Core.Communication;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.Internal;
using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Starts and stops the recordings that the device writes to its SD card, and remembers how the
/// last one ended.
/// </summary>
/// <param name="host">The device.</param>
/// <param name="card">The operations that a start shares with the others: the listing, the stream, the error queue.</param>
/// <param name="bus">The bus that a log claims.</param>
/// <param name="formatter">Asked first, because a format can still hold the card.</param>
/// <param name="protectGate">Held by a change of the card's CRC protection, which must not overlap a start.</param>
internal sealed class SdCardLogger(
    ISdCardOperationHost host, SdCardOperations card, SdCardBus bus, SdCardFormatter formatter, SemaphoreSlim protectGate)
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
    /// The name of a log that starts at <paramref name="localTime"/> and was given none.
    /// </summary>
    internal static string GenerateLogFileName(DateTime localTime, SdCardLogFormat format)
    {
        var extension = format switch
        {
            SdCardLogFormat.Json => ".json",
            SdCardLogFormat.Csv => ".csv",
            _ => ".bin",
        };

        // Invariant culture: with the user's, the date is in the calendar of the region (2569 for
        // 2026 in Thailand), and the name is read back as a Gregorian date.
        return string.Create(CultureInfo.InvariantCulture, $"log_{localTime:yyyyMMdd_HHmmss}{extension}");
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
    /// <param name="overwrite">Whether the log may replace a file that is on the card.</param>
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
    /// The analog channels and the digital port enable are set from Core's record of the channels
    /// before the start (issue #1100), since the device otherwise keeps whatever an earlier session,
    /// or a second client, left.
    /// </para>
    /// </remarks>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="SdCardRequiresUsbException">Thrown when the device is not connected over USB/serial.</exception>
    /// <exception cref="SdCardBusyException">Thrown when an SD log is already starting, recording or stopping.</exception>
    /// <exception cref="SdCardLogStartRefusedException">Thrown when the device queued an error for the start.</exception>
    /// <exception cref="DeviceCommandFailedException">Thrown when the start could not be confirmed from the error queue.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    internal async Task<SdCardRecording> StartAsync(
        string? fileName = null,
        SdCardLogFormat format = SdCardLogFormat.Protobuf,
        CancellationToken cancellationToken = default,
        bool overwrite = false)
    {
        host.EnsureConnected();

        if (!host.IsUsbConnection)
        {
            throw new SdCardRequiresUsbException(
                "SD card logging requires a USB/serial connection. Starting a logging session " +
                "disables the LAN interface to give the SD card the shared SPI bus, which over " +
                "a network connection would drop the very link the command arrived on. " +
                "Listing, downloading and deleting SD files work over WiFi only on firmware " +
                "newer than v3.10.0.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        var nameIsGenerated = string.IsNullOrWhiteSpace(fileName);
        var localTime = host.TimeProvider.GetLocalNow().DateTime;
        var logFileName = !nameIsGenerated
            ? fileName!
            // Local wall clock, read through the device's clock (issue #637): the name a
            // user sees on the card should match the clock on the wall where the device is,
            // and reading it through the provider is what makes the generated name
            // deterministic in a test instead of whatever second the run landed on.
            : GenerateLogFileName(localTime, format);

        // Before the first send: a bad name must not leave LAN switched off behind it.
        ScpiMessageProducer.ValidateSdFileName(logFileName);

        // SdCardLogFormat integer values map 1:1 to the SYSTem:STReam:FORmat SCPI argument
        var formatCommand = ScpiMessageProducer.SetStreamFormat((int)format);

        await formatter.ResolveUnfinishedAsync(cancellationToken).ConfigureAwait(false);

        // Firmware before 3.10.0 empties a file of that name when the log starts, and says nothing.
        // A generated name can be taken too: the clock of the computer can go back. It then takes a
        // later second. A card that cannot be listed gets no log: nobody knows which names are free.
        var deviceProtectsFiles = host.Supports(DeviceFeature.SdLogOverwriteProtection);
        if (!overwrite && !deviceProtectsFiles)
        {
            var files = (await card.ReadListingAsync(cancellationToken).ConfigureAwait(false)).Files;
            while (SdCardLogNames.FindFileALogWouldReplace(files, logFileName) is { } file)
            {
                if (!nameIsGenerated)
                {
                    throw new SdCardLogStartRefusedException(logFileName, file.RelativePath);
                }

                localTime = localTime.AddSeconds(1);
                logFileName = GenerateLogFileName(localTime, format);
            }
        }

        // Before the first command: the start itself, and the cleanup of one that fails, would end
        // what another client streams or records. And before the gate: the question takes the device's
        // operation lock, and a CRC protection change takes that lock before the gate.
        var streamsHere = await card.StreamsToThisConnectionAsync(connection: null, cancellationToken).ConfigureAwait(false);

        // Under the CRC protection gate: a change that is running has already checked for a log
        // and is about to send, or has sent, its defensive stream stop, which would end this one.
        // Waiting here lets it finish and confirm the card first.
        await protectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Recorded before the first command, so the other SD operations — and a second start —
            // refuse from here on rather than only once the last command has gone (issue #941).
            bus.Claim(SdBusMode.LogStarting);
        }
        finally
        {
            protectGate.Release();
        }

        SdCardRecording recording;
        var wasLiveStreaming = false;
        try
        {
            // A live stream is stopped first, so the queue can be read: a text exchange during
            // it would misframe its frames. The SD start would stop it anyway, and a start that
            // fails resumes it (RestoreStreamingIfNeeded below).
            wasLiveStreaming = streamsHere && host.IsStreaming && card.PauseStreamingForSdOperation();

            // Empty the error queue, so what it holds after the start came from the start and not
            // from an earlier command (issue #1086). Asked again when a reply goes missing; if no
            // read reaches "No error", nothing is sent, since an earlier error left there would
            // be read after the start and taken for its refusal.
            await EmptyErrorQueueBeforeLogStartAsync(cancellationToken).ConfigureAwait(false);

            // SD card and LAN share the SPI bus on the hardware, so LAN must be
            // disabled before the SD card can be used.
            host.Send(ScpiMessageProducer.DisableNetworkLan);
            await Task.Delay(SdLogStartCommandSpacing, host.TimeProvider, cancellationToken).ConfigureAwait(false);

            host.Send(ScpiMessageProducer.EnableStorageSd);
            await Task.Delay(SdLogStartCommandSpacing, host.TimeProvider, cancellationToken).ConfigureAwait(false);

            // Route the data stream to the SD card interface.
            host.Send(ScpiMessageProducer.SetStreamInterface(StreamInterface.SdCard));
            await Task.Delay(SdLogStartCommandSpacing, host.TimeProvider, cancellationToken).ConfigureAwait(false);

            host.Send(ScpiMessageProducer.SetSdLoggingFileName(logFileName, overwrite && deviceProtectsFiles));
            await Task.Delay(SdLogStartCommandSpacing, host.TimeProvider, cancellationToken).ConfigureAwait(false);

            host.Send(formatCommand);
            await Task.Delay(SdLogStartCommandSpacing, host.TimeProvider, cancellationToken).ConfigureAwait(false);

            // The channels the log records, as Core holds them. A second client can have changed the
            // analog ones, and the log would then have its channels under the names of these.
            host.SendEnabledAnalogChannels();
            await Task.Delay(SdLogStartCommandSpacing, host.TimeProvider, cancellationToken).ConfigureAwait(false);

            // The device records its digital port when the port enable is on, and keeps that enable
            // from whatever session set it last, so it is set here from Core's own record (issue
            // #1100). Not when the device has described no digital channel: there is nothing to set
            // it from.
            var (_, digitalChannels, hasDigitalChannels) = RecordedChannels();
            if (hasDigitalChannels)
            {
                host.Send(digitalChannels.Length > 0
                    ? ScpiMessageProducer.EnableDioPorts
                    : ScpiMessageProducer.DisableDioPorts);
                await Task.Delay(SdLogStartCommandSpacing, host.TimeProvider, cancellationToken).ConfigureAwait(false);
            }

            // Checked here, once the stream is routed to the card in its format and channel set:
            // that is the configuration the device checks the rate against. A rate inherited
            // from a faster USB stream would otherwise be refused, and nothing recorded.
            await host.LowerInheritedStreamingFrequencyAsync(cancellationToken).ConfigureAwait(false);

            var startCommand = ScpiMessageProducer.StartStreaming(host.SampleRateHz).Data;
            await ConfirmLogSetupAsync(logFileName, startCommand, cancellationToken).ConfigureAwait(false);
            // Before the start and not after it: one that then fails may have emptied the file.
            card.ForgetListedSizes(logFileName);
            host.StartSdCardLogStream(host.SampleRateHz);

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
            bus.Move(SdBusMode.LogStarting, SdBusMode.Logging);
            LastLogWasTakenOver = false;
            LastLogEndedEarly = false;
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

            // This start silenced a live stream that was running before it. Its consumer would
            // otherwise go quiet with no error, the failure #533 fixed for the other SD operations,
            // so it is resumed the same way.
            card.RestoreStreamingIfNeeded(wasLiveStreaming);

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
            if (await card.ReadErrorQueueAsync(cancellationToken).ConfigureAwait(false) is { ReachedEmpty: true })
            {
                return;
            }
        }

        throw DeviceCommandFailedException.NotSent(
            ScpiMessageProducer.StartStreaming(host.SampleRateHz).Data,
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
        if (await card.ReadErrorQueueAsync(cancellationToken, firstResponseTimeout: firstReplyTimeout).ConfigureAwait(false) is { } first)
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

        if (await card.ReadErrorQueueAsync(cancellationToken, firstResponseTimeout: firstReplyTimeout).ConfigureAwait(false)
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
        var channels = host.SnapshotChannels();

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
    internal async Task StopAsync(CancellationToken cancellationToken = default)
    {
        host.EnsureConnected(cancellationToken);

        // Nothing of this object is left to stop, and the other client can still have the device.
        if (LastLogWasTakenOver && !host.IsStreaming)
        {
            return;
        }

        bus.ClaimForLogStop();
        try
        {
            EndClaimedLog(await host.AskWhatBecameOfTheLogAsync(cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            ReleaseBusAfterLogStop();
        }
    }

    /// <summary>
    /// <see cref="StopAsync"/> for <see cref="DaqifiStreamingDevice.StopStreaming"/>
    /// during a log.
    /// </summary>
    /// <returns><c>false</c>, with nothing sent, when the log has ended meanwhile.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="SdCardBusyException">An SD log start, or another stop, is still going out.</exception>
    internal bool TryStop()
    {
        host.EnsureConnected();

        bus.ClaimForLogStop();
        try
        {
            if (!host.IsLoggingToSdCard)
            {
                return false;
            }

            EndClaimedLog(Task.Run(() => host.AskWhatBecameOfTheLogAsync(CancellationToken.None))
                .GetAwaiter().GetResult());
            return true;
        }
        finally
        {
            ReleaseBusAfterLogStop();
        }
    }

    /// <summary>
    /// Whether the last log of this object ended without a stop, because another client had the device.
    /// </summary>
    internal bool LastLogWasTakenOver { get; private set; }

    /// <inheritdoc cref="DaqifiStreamingDevice.LastSdCardLogEndedEarly"/>
    internal bool LastLogEndedEarly { get; private set; }

    /// <summary>Forgets how the last log ended, because it was one of a connection that is gone.</summary>
    internal void OnConnectionEnded()
    {
        LastLogWasTakenOver = false;
        LastLogEndedEarly = false;
    }

    /// <summary>Ends the log this stop has claimed the bus for.</summary>
    /// <param name="fate">What the device said about the log.</param>
    private void EndClaimedLog(SdCardLogFate fate)
    {
        if (fate != SdCardLogFate.TakenOver)
        {
            SendLogStopSequence();
            LastLogEndedEarly |= fate == SdCardLogFate.Ended;
            return;
        }

        // The stop would end their stream, and the commands after it would change its format and route.
        LastLogWasTakenOver = true;
        LastLogEndedEarly = true;
        host.EndSdCardLogWithoutStop();
    }

    /// <summary>
    /// Sends everything that ends a logging session and puts the device back as live streaming
    /// and the other SD operations expect it, whoever has the device: what
    /// <see cref="DaqifiStreamingDevice.StopStreamingAsync"/> does during a log. The same commands as
    /// <see cref="StopAsync"/>, so the two cannot drift (issue #932).
    /// </summary>
    /// <remarks>
    /// The session ends as soon as the stop has gone out, not after the last command: the firmware
    /// closes the log on the stop itself, so from there the card is free. If a later command
    /// fails, the connection has failed with it. <see cref="StopAsync"/> sends the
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
    internal void EndSession()
    {
        bus.ClaimForLogStop();
        SendLogStopSequenceAndReleaseBus();
    }

    /// <summary>
    /// Moves the bus from <paramref name="from"/> to <see cref="SdBusMode.LogEnding"/> and sends
    /// the stop sequence, or returns <c>false</c> without sending anything when the bus was no
    /// longer in <paramref name="from"/>. Called directly, from
    /// <see cref="SdBusMode.LogStarting"/>, only by the failure cleanup of
    /// <see cref="StartAsync"/>, which owns that mode.
    /// </summary>
    private bool TryEndLoggingSessionFrom(SdBusMode from)
    {
        // Never LogEnding -> LogEnding: the claim must be exclusive, or two stops each run the
        // sequence and the first to finish releases the bus under the other.
        if (from == SdBusMode.LogEnding || !bus.Move(from, SdBusMode.LogEnding))
        {
            return false;
        }

        SendLogStopSequenceAndReleaseBus();
        return true;
    }

    private void SendLogStopSequenceAndReleaseBus()
    {
        try
        {
            SendLogStopSequence();
        }
        finally
        {
            ReleaseBusAfterLogStop();
        }
    }

    /// <summary>
    /// Hands the bus on from <see cref="SdBusMode.LogEnding"/>. A stop that could not be sent leaves
    /// the session, and so the bus, with the log. The stop owns that mode, so nothing else has moved it.
    /// </summary>
    private void ReleaseBusAfterLogStop() => bus.Move(
        SdBusMode.LogEnding,
        host.IsLoggingToSdCard ? SdBusMode.Logging : SdBusMode.LanActive);

    private void SendLogStopSequence()
    {
        // Read ahead of the stop, which ends the session.
        var endedEarly = host.SamplesCameDuringTheLog;

        // Defensive: always send stop command even if IsStreaming is stale (see issue #118)
        host.SendStreamStop();
        LastLogEndedEarly |= endedEarly;

        // Put the stream encoding back to protobuf, the format the library runs live streaming in
        // (DaqifiDevice.InitializeAsync sets it at connect time, and the frame decoder reads
        // nothing else). StartAsync sets SYSTem:STReam:FORmat to the session's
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
        host.Send(ScpiMessageProducer.SetProtobufStreamFormat);

        host.Send(ScpiMessageProducer.DisableStorageSd);

        // Restore stream interface to USB so subsequent non-SD operations work.
        if (host.IsUsbConnection)
        {
            host.Send(ScpiMessageProducer.SetStreamInterface(StreamInterface.Usb));

            // Re-enable LAN interface. StartAsync disables LAN because
            // the SD card and WiFi/LAN share the SPI bus on the hardware.
            //
            // Only over USB, and for the same reason PrepareWifiInterface() is transport-aware:
            // over WiFi/TCP the LAN was never disabled (nothing can disable it from the other
            // end of the connection it carries), and LAN:ENAbled 1 re-initializes the WiFi
            // module — which would drop the very link this command arrived on. A session that
            // logged over USB, disconnected, and came back over WiFi could otherwise call this
            // and cut itself off (#327).
            host.Send(ScpiMessageProducer.EnableNetworkLan);
        }
    }
}
