using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.Internal;
using Daqifi.Core.Device;

namespace Daqifi.Core.Device.Diagnostics;

/// <summary>
/// The <see cref="IDeviceDiagnostics"/> implementation, extracted from
/// <see cref="DaqifiStreamingDevice"/> so the device delegates rather than hosts it.
/// </summary>
/// <remarks>
/// <para>
/// Each method issues a single SCPI query/command as a text command (the device's reader frames
/// reply lines instead of protobuf for the exchange, same as the SD and LAN-chip queries) and hands the response to a
/// tolerant parser. Unlike the SD operations these do not switch the SPI bus, so there is no
/// PrepareSdInterface / settle delay; and they deliberately do not stop streaming, so they can
/// be issued mid-capture.
/// </para>
/// <para>
/// Not stopping the stream has a cost the tolerant parsers used to hide. Pausing the protobuf
/// consumer does not tell the firmware to stop, so protobuf frame bytes keep arriving and land
/// on the front of the reply's first line; the parser drops what it cannot recognise, and the
/// caller gets a plausible-looking result with a counter silently missing (issue #537). The
/// four queries whose entire value is machine-parsed numbers therefore check for that evidence
/// and throw <see cref="DeviceDiagnosticsCorruptedResponseException"/> instead of reporting a
/// partial answer as a whole one.
/// </para>
/// </remarks>
internal sealed class DeviceDiagnosticsOperations : IDeviceDiagnostics
{
    /// <summary>Time allowed for the first diagnostics response line. Generous because
    /// <c>SYSTem:LOG?</c> and the stats queries can emit dozens of lines.</summary>
    private static readonly TimeSpan DiagnosticsResponseTimeout = TimeSpan.FromSeconds(2);

    private readonly IDeviceOperationHost _host;

    internal DeviceDiagnosticsOperations(IDeviceOperationHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SystemLogEntry>> DrainSystemLogAsync(CancellationToken cancellationToken = default)
    {
        _host.EnsureConnected(cancellationToken);

        // keepBlankLines is what makes "the log is empty" distinguishable from
        // "the device never answered" (issue #543). Both used to arrive here as an
        // empty list, so a silent link, a wedged text exchange, or an unsupported
        // header all reported as "your log is empty" -- the least useful answer a
        // DIAGNOSTICS call can give, because it is indistinguishable from health.
        //
        // An empty log answers a single blank line; a populated log answers its
        // entries (measured on a bench Nq1 running 3.7.2 with a raw pyserial probe:
        // an empty log answers b'\r\n' in 6 ms). Firmware before
        // daqifi-nyquist-firmware#1463 also adds a trailing blank line after a
        // populated log; later firmware does not. Either way the device sends at
        // least one line, so ANY line reaching us -- blank or not -- means the
        // device answered.
        var raw = await _host.ExecuteTextCommandAsync(
            () => _host.Send(ScpiMessageProducer.GetSystemLog),
            responseTimeout: DiagnosticsResponseTimeout,
            cancellationToken: cancellationToken,
            keepBlankLines: true).ConfigureAwait(false);

        if (raw.Count == 0)
        {
            throw new DeviceDiagnosticsException(
                "The device did not answer SYSTem:LOG? - not even the blank line that "
                + "an empty log answers. This is a silent or unresponsive device, "
                + "not an empty log.",
                raw);
        }

        // Belt and braces, not load-bearing: SystemLogParser.Parse and
        // ScpiResponseClassifier.IsErrorOnlyResponse both skip blank lines already
        // (the latter explicitly, via IsNullOrWhiteSpace), so keeping the terminator
        // would change neither. Mutation-tested: removing this line breaks nothing.
        // It stays so the contract of this seam -- everything downstream sees the
        // same content lines it saw before keepBlankLines existed -- holds by
        // construction rather than by depending on two other components' internals.
        var lines = raw.Where(line => line.Length > 0).ToList();

        var entries = SystemLogParser.Parse(lines);

        // The parser drops error/status lines, so an error-only response would
        // otherwise be indistinguishable from a genuinely empty log buffer.
        // Surface a command failure (e.g. unsupported on below-floor firmware)
        // rather than returning a misleading empty list.
        ThrowIfErrorOnlyResponse(entries.Count, lines, "read the system log");

        return entries;
    }

    /// <inheritdoc />
    public async Task ClearSystemLogAsync(CancellationToken cancellationToken = default)
    {
        _host.EnsureConnected(cancellationToken);

        // Success is read from the error queue, not from the "Log cleared" ack the firmware is
        // dropping (#991).
        await ExecuteConfirmedAsync(
            ScpiMessageProducer.ClearSystemLog,
            readBack: null,
            "clear the system log",
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<LogLevelSetting> SetLogLevelAsync(string module, DeviceLogLevel level, CancellationToken cancellationToken = default)
    {
        // Build the command first so argument validation (ArgumentException /
        // ArgumentOutOfRangeException) surfaces the same way regardless of
        // connection state, matching SetAnalogOutput / SetDioDirection.
        var command = ScpiMessageProducer.SetLogLevel(module, level);

        _host.EnsureConnected(cancellationToken);

        // The applied level is read back with SYSTem:LOG:LEVel? rather than parsed from the set's
        // echo, which the firmware is dropping (#991); acceptance comes from the error queue.
        var lines = await ExecuteConfirmedAsync(
            command,
            ScpiMessageProducer.GetLogLevels,
            $"set log level {level} for module '{module}'",
            cancellationToken).ConfigureAwait(false);

        // After the rejection check: a device that answered "no" gave a real answer, and that
        // diagnosis is more useful than "your reply was mangled". Before the parse, because a
        // mangled read-back is exactly why the parse below is about to fail.
        ThrowIfCorruptedByStreamData(lines, $"the log-level command for module '{module}'");

        if (LogLevelParser.TryParseModule(lines, module, out var setting))
        {
            return setting;
        }

        throw new DeviceDiagnosticsException(
            $"Setting the log level for module '{module}' returned an unparseable response.",
            lines);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetCommandHistoryAsync(CancellationToken cancellationToken = default)
    {
        _host.EnsureConnected(cancellationToken);

        var lines = await _host.ExecuteTextCommandAsync(
            () => _host.Send(ScpiMessageProducer.GetCommandHistory),
            responseTimeout: DiagnosticsResponseTimeout,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var commands = CommandHistoryParser.Parse(lines);

        // An empty list is valid ("No command history"), but an error-only
        // response is a failure — distinguish the two. The "No command history"
        // marker is not an error line, so it never trips this check.
        ThrowIfErrorOnlyResponse(commands.Count, lines, "read the command history");

        // The device always answers this query: with its history, or with the marker. Firmware
        // 3.10.0 refuses the query during a stream and says so only in the error queue, so the
        // reply is nothing, or nothing but stream frames read as text. That is no empty history.
        if (commands.Count == 0 && !CommandHistoryParser.HasNoHistoryMarker(lines))
        {
            throw new DeviceDiagnosticsException(
                "The device did not answer SYSTem:LOG:CMDHistory? with a command history. "
                + "Firmware 3.10.0 and newer refuses the query during a stream: stop streaming and "
                + "query again.",
                lines);
        }

        return commands;
    }

    /// <inheritdoc />
    public async Task TestSystemLogAsync(CancellationToken cancellationToken = default)
    {
        _host.EnsureConnected(cancellationToken);

        // Success is read from the error queue, not from the "Added test log messages" ack the
        // firmware is dropping (#991).
        await ExecuteConfirmedAsync(
            ScpiMessageProducer.TestSystemLog,
            readBack: null,
            "run the system-log self-test",
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> GetSystemErrorCountAsync(CancellationToken cancellationToken = default)
    {
        _host.EnsureConnected(cancellationToken);

        var lines = await _host.ExecuteTextCommandAsync(
            () => _host.Send(ScpiMessageProducer.GetSystemErrorCount),
            responseTimeout: DiagnosticsResponseTimeout,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        ThrowIfCorruptedByStreamData(lines, "the error-count query");

        if (LineParsing.TryParseFirst<int>(lines, static (string? line, out int count) =>
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                count = 0;
                return false;
            }

            return int.TryParse(line.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out count);
        }, out var errorCount))
        {
            return errorCount;
        }

        throw new DeviceDiagnosticsException(
            "The error-count query returned an unparseable response.",
            lines);
    }

    /// <inheritdoc />
    public async Task<StreamStats> GetStreamStatsAsync(CancellationToken cancellationToken = default)
    {
        _host.EnsureConnected(cancellationToken);

        var lines = await _host.ExecuteTextCommandAsync(
            () => _host.Send(ScpiMessageProducer.GetStreamStats),
            responseTimeout: DiagnosticsResponseTimeout,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        ThrowIfCorruptedByStreamData(lines, "the streaming-stats query");

        if (StreamStatsParser.TryParse(lines, out var stats))
        {
            return stats;
        }

        throw new DeviceDiagnosticsException(
            "The streaming-stats query returned an unparseable response.",
            lines);
    }

    /// <inheritdoc />
    public async Task<MemoryDiagnostics> GetMemoryDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        _host.EnsureConnected(cancellationToken);

        var lines = await _host.ExecuteTextCommandAsync(
            () => _host.Send(ScpiMessageProducer.GetMemoryDiagnostics),
            responseTimeout: DiagnosticsResponseTimeout,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        ThrowIfCorruptedByStreamData(lines, "the memory-diagnostics query");

        if (MemoryDiagnosticsParser.TryParse(lines, out var diagnostics))
        {
            return diagnostics;
        }

        throw new DeviceDiagnosticsException(
            "The memory-diagnostics query returned an unparseable response.",
            lines);
    }

    /// <summary>
    /// Sends a diagnostics setting, optionally a read-back query, and <c>SYSTem:ERRor?</c> in one
    /// text exchange, and throws <see cref="DeviceDiagnosticsException"/> if the device refused the
    /// setting. Returns every line of the exchange so a caller can parse its read-back.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The verdict comes from the error queue (issue #991): today's firmware also prints an
    /// acknowledgement and a <c>**ERROR</c> line, and daqifi-nyquist-firmware#1274 removes both,
    /// so neither can be what success is decided from. <see cref="ErrorQueueVerdict"/> reads the
    /// queue reply by its shape, so it is found whatever leftover text arrives ahead of it.
    /// </para>
    /// <para>
    /// The queue is drained first, and the drain and the exchange run together under
    /// <see cref="IDeviceOperationHost.RunExclusiveAsync"/>, so the entry the query pops is this
    /// command's own — the pattern <see cref="DeviceAdministrationOperations"/> uses to confirm its
    /// commands. The drain discards whatever the queue held beforehand.
    /// </para>
    /// <para>
    /// <c>SYSTem:ERRor?</c> goes last so a refusal of the setting is the entry it pops: a read-back
    /// query sent between them cannot fail on its own.
    /// </para>
    /// <para>
    /// When no usable verdict arrives at all — a reply mangled by stream frames (#537), or a device
    /// that said nothing — the outcome is unknown, and that is reported rather than treated as a
    /// success: see <see cref="ThrowOutcomeUnknown"/>. The command is not sent again, because it
    /// may already have taken effect.
    /// </para>
    /// </remarks>
    private async Task<IReadOnlyList<string>> ExecuteConfirmedAsync(
        IOutboundMessage<string> command,
        IOutboundMessage<string>? readBack,
        string operation,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> lines = Array.Empty<string>();

        await _host.RunExclusiveAsync(
            async ct =>
            {
                await _host.DrainErrorQueueAsync(ErrorQueueDrainCap, ct).ConfigureAwait(false);

                lines = await _host.ExecuteTextCommandAsync(
                    () =>
                    {
                        _host.Send(command);
                        if (readBack != null)
                        {
                            _host.Send(readBack);
                        }

                        _host.Send(ScpiMessageProducer.GetSystemError);
                    },
                    responseTimeout: DiagnosticsResponseTimeout,
                    completionTimeout: ConfirmationCompletionTimeout,
                    cancellationToken: ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        var verdict = ErrorQueueVerdict.Read(lines);
        if (verdict.IsRefusal)
        {
            throw new DeviceDiagnosticsException(
                $"The device returned an error while attempting to {operation}: {verdict.ErrorLine}",
                lines);
        }

        if (!verdict.Answered)
        {
            ThrowOutcomeUnknown(lines, operation);
        }

        return lines;
    }

    /// <summary>
    /// Cap on the drain before a confirmed setting. A healthy device converges on the first
    /// iteration; a deeper queue is a device with bigger problems, and the verdict will say so.
    /// Same value as <see cref="DeviceAdministrationOperations"/>' own cap.
    /// </summary>
    private const int ErrorQueueDrainCap = 16;

    /// <summary>
    /// Inactivity window that ends a confirmed setting's exchange. Longer than the 250 ms default
    /// for the reason <see cref="DeviceAdministrationOperations"/> gives for its own: on a device
    /// that echoes commands the first line is the echo, and this window — not the response
    /// timeout — has to cover the gap between it and the queue reply.
    /// </summary>
    private static readonly TimeSpan ConfirmationCompletionTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Throws because a confirmed setting got no usable verdict from the error queue, so whether the
    /// device applied it is unknown. A reply with stream frames welded into it (#537) throws
    /// <see cref="DeviceDiagnosticsCorruptedResponseException"/>, since stopping the stream is what
    /// lets a retry succeed; any other reply (including none at all) throws
    /// <see cref="DeviceDiagnosticsException"/>. Either way the raw reply is preserved, and the
    /// command is not replayed: it may already have taken effect.
    /// </summary>
    private static void ThrowOutcomeUnknown(IReadOnlyList<string> lines, string operation)
    {
        const string unknown = "the device did not confirm whether the command was applied, so it may or may not have "
            + "taken effect. Check the device's state before sending it again.";

        if (ScpiResponseClassifier.ContainsBinaryCorruptedLine(lines))
        {
            throw new DeviceDiagnosticsCorruptedResponseException(
                $"The reply to the attempt to {operation} arrived with binary streaming data welded into it, "
                + $"and {unknown} Stop streaming first.",
                lines);
        }

        throw new DeviceDiagnosticsException(
            $"No error-queue verdict arrived for the attempt to {operation}: {unknown}",
            lines);
    }

    /// <summary>
    /// Throws a <see cref="DeviceDiagnosticsCorruptedResponseException"/> when the device's reply
    /// arrived with non-text bytes welded into it — the signature of protobuf frames from a
    /// stream the firmware never stopped emitting (issue #537). Without this the tolerant
    /// parsers below drop the mangled line and return the rest, which reads as a complete
    /// answer with a counter missing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Applied only to the four queries whose whole value is machine-parsed numbers, where a
    /// dropped line is invisible data loss. Deliberately NOT applied elsewhere, and both
    /// exclusions matter:
    /// </para>
    /// <para>
    /// <see cref="DrainSystemLogAsync"/> and <see cref="GetCommandHistoryAsync"/> return
    /// firmware-authored text, one entry per line. Losing one entry out of ten is visible in the
    /// result, and the log read is destructive on the device — the buffer is cleared by the very
    /// query that read it — so throwing the surviving entries away would destroy more than it
    /// protects. Their parsers instead reject the mangled lines individually, which is what keeps
    /// stream noise from being reported as log entries (issue #682): <see cref="SystemLogParser"/>
    /// applies <see cref="ScpiResponseClassifier.IsBinaryCorruptedLine"/> per line, and
    /// <see cref="CommandHistoryParser"/> gets it for free from requiring each line to match
    /// <c>&lt;int&gt;: &lt;text&gt;</c>.
    /// </para>
    /// <para>
    /// <see cref="ClearSystemLogAsync"/> and <see cref="TestSystemLogAsync"/> answer with a short
    /// ack, not a result, so a mangled ack alone does not fail them: their outcome is the error
    /// queue's verdict, and only a missing or mangled verdict fails them (see
    /// <see cref="ThrowOutcomeUnknown"/>).
    /// </para>
    /// <para>
    /// Not retried either: the interference lasts as long as the stream does, so a second
    /// attempt meets the same frames. Stopping the stream is the caller's call to make, not
    /// Core's.
    /// </para>
    /// </remarks>
    private static void ThrowIfCorruptedByStreamData(IReadOnlyList<string> lines, string operation)
    {
        if (!ScpiResponseClassifier.ContainsBinaryCorruptedLine(lines))
        {
            return;
        }

        throw new DeviceDiagnosticsCorruptedResponseException(
            $"The reply to {operation} arrived with binary streaming data welded into it, so the "
            + "values it carries are incomplete. This happens when the query runs while the device "
            + "is streaming: pausing Core's protobuf reader does not stop the firmware, so its "
            + "frames land on the front of the reply. Stop streaming and query again.",
            lines);
    }

    /// <summary>
    /// Throws a <see cref="DeviceDiagnosticsException"/> when a diagnostics command produced no
    /// usable result and the device's response consisted solely of SCPI error/status lines —
    /// i.e. the command failed (commonly an unsupported header on below-floor firmware) rather
    /// than legitimately returning nothing. A truly empty response (no lines) is treated as
    /// success so callers can distinguish "empty log" from "command failed".
    /// </summary>
    private static void ThrowIfErrorOnlyResponse(int parsedResultCount, IReadOnlyList<string> lines, string operation)
    {
        if (parsedResultCount == 0 && ScpiResponseClassifier.IsErrorOnlyResponse(lines))
        {
            throw new DeviceDiagnosticsException(
                $"The device returned an error while attempting to {operation}.",
                lines);
        }
    }
}
