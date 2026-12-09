using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.Internal;

namespace Daqifi.Core.Device.Network;

/// <summary>
/// The <see cref="IWifiLinkStatusProvider"/> implementation behind <see cref="DaqifiStreamingDevice"/>:
/// the firmware v3.9.0 live WiFi queries, <c>LAN:CONnected?</c> and <c>LAN:NETType? 1</c>, and the
/// active address, <c>LAN:ADDRess?</c>.
/// </summary>
internal sealed class WifiLinkStatusOperations : IWifiLinkStatusProvider
{
    /// <summary>
    /// SCPI execution error. From <c>LAN:CONnected?</c> it has exactly one source in firmware
    /// v3.9.0 (<c>SCPI_LANConnectedGet</c>): WiFi is disabled or the device is in standby.
    /// </summary>
    private const int ScpiErrorExecution = -200;

    /// <summary>
    /// SCPI "Undefined header": the firmware does not know the command at all, which means it
    /// predates v3.9.0 whatever version it reported.
    /// </summary>
    private const int ScpiErrorUndefinedHeader = -113;

    /// <summary>
    /// Cap on the drain ahead of each query, the same as the identify query's: a healthy device
    /// converges on the first read.
    /// </summary>
    private const int ErrorQueueDrainCap = 16;

    private readonly IDeviceOperationHost _host;

    internal WifiLinkStatusOperations(IDeviceOperationHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    /// <inheritdoc />
    public async Task<WifiLinkState> GetWifiLinkStateAsync(CancellationToken cancellationToken = default)
    {
        var message = ScpiMessageProducer.GetLanConnected;
        var (lines, refusal) = await QueryAsync(message, cancellationToken).ConfigureAwait(false);
        var command = message.Data.Trim();

        if (refusal.IsRefusal)
        {
            // The documented "WiFi not ready" answer for a disabled or powered-down radio. It is a
            // state the caller asked about, not a failed query, so it comes back as a value. The
            // query's own SYSTem:ERRor? already popped the entry, so repeated standby polls leave
            // nothing queued.
            if (refusal.ErrorCode == ScpiErrorExecution)
            {
                return WifiLinkState.Unavailable;
            }

            throw Refusal(command, refusal, lines);
        }

        var reply = FirstReplyLine(lines);
        if (reply == null)
        {
            throw new DeviceCommandFailedException(command);
        }

        // Compared whole, never by prefix: INIT and INITFAULT share one and mean opposite things.
        return reply.ToUpperInvariant() switch
        {
            "CONNECTED" => WifiLinkState.Connected,
            "APIDLE" => WifiLinkState.AccessPointIdle,
            "NOLINK" => WifiLinkState.NoLink,
            "INITFAULT" => WifiLinkState.InitializationFault,
            "INIT" => WifiLinkState.Initializing,
            _ => throw new DeviceCommandFailedException(command, reply)
        };
    }

    /// <inheritdoc />
    public async Task<WifiMode?> GetActiveWifiModeAsync(CancellationToken cancellationToken = default)
    {
        var message = ScpiMessageProducer.GetLanActiveWifiMode;
        var (lines, refusal) = await QueryAsync(message, cancellationToken).ConfigureAwait(false);
        var command = message.Data.Trim();

        if (refusal.IsRefusal)
        {
            throw Refusal(command, refusal, lines);
        }

        var reply = FirstReplyLine(lines);
        if (reply == null)
        {
            throw new DeviceCommandFailedException(command);
        }

        if (!int.TryParse(reply, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mode))
        {
            throw new DeviceCommandFailedException(command, reply);
        }

        return mode switch
        {
            0 => null,
            (int)WifiMode.ExistingNetwork => WifiMode.ExistingNetwork,
            (int)WifiMode.SelfHosted => WifiMode.SelfHosted,
            _ => throw new DeviceCommandFailedException(command, reply)
        };
    }

    /// <inheritdoc />
    public async Task<IPAddress?> GetActiveIpAddressAsync(CancellationToken cancellationToken = default)
    {
        var message = ScpiMessageProducer.GetLanAddress;
        var (lines, refusal) = await QueryAsync(message, cancellationToken).ConfigureAwait(false);
        var command = message.Data.Trim();

        if (refusal.IsRefusal)
        {
            // The same guard as LAN:CONnected? (SCPI_LANRequireWiFiReady): WiFi off or standby,
            // so the device has no address to report.
            if (refusal.ErrorCode == ScpiErrorExecution)
            {
                return null;
            }

            throw Refusal(command, refusal, lines);
        }

        var reply = FirstReplyLine(lines);
        if (reply == null)
        {
            throw new DeviceCommandFailedException(command);
        }

        // The firmware writes the address with inet_ntop as a bare dotted quad; tolerate quotes
        // in case a later firmware returns it as a SCPI string. Anything else is not an address.
        var text = reply.Trim('"');
        if (!IsDottedQuad(text)
            || !IPAddress.TryParse(text, out var address)
            || address.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new DeviceCommandFailedException(command, reply);
        }

        // 0.0.0.0 is what the firmware holds while the link is down.
        return address.Equals(IPAddress.Any) ? null : address;
    }

    /// <summary>
    /// Whether <paramref name="text"/> has the four-part dotted form. <see cref="IPAddress.TryParse(string?, out IPAddress?)"/>
    /// alone also accepts shortened forms such as <c>1</c> or <c>10.1</c>, which no device sends.
    /// </summary>
    private static bool IsDottedQuad(string text)
    {
        var dots = 0;
        foreach (var c in text)
        {
            if (c == '.')
            {
                dots++;
            }
            else if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return dots == 3;
    }

    /// <summary>
    /// Runs one gated query and reads the device's verdict on it from the error queue. Connectivity
    /// is checked before the feature gate, because a disconnected device has no firmware version to
    /// gate on and would otherwise be reported as unsupported rather than disconnected.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Whether the device refused the query is read from its error queue, not from the
    /// <c>**ERROR</c> line it volunteers today and is dropping (#991, #1162,
    /// daqifi-nyquist-firmware#1274): the queue is drained, then the query and
    /// <c>SYSTem:ERRor?</c> go out in one exchange, all under the device's exclusive operation so
    /// no other caller's command can queue an entry in between. The <c>SYSTem:ERRor?</c> also pops
    /// the query's own entry, so a <c>-200</c> that is reported as a value (standby) is not left
    /// queued for a later reader to take as its own refusal.
    /// </para>
    /// <para>
    /// A queue reply only belongs to the query when the drain read the queue down to empty. After a
    /// drain that stopped early (a lost reply, or the cap) a refusal-shaped queue reply may be an
    /// older entry, so it is not reported as the query's refusal; the query's own reply, if any,
    /// is read as usual. A volunteered line still counts, even next to such a queue reply: it
    /// arrives with the query that caused it (<see cref="ErrorQueueVerdict.ReadAfterDrain"/>).
    /// </para>
    /// </remarks>
    /// <returns>Every line of the exchange, and the verdict when it is a refusal that belongs to
    /// this query (otherwise the default, which is not a refusal).</returns>
    private async Task<(IReadOnlyList<string> Lines, ErrorQueueVerdict Refusal)> QueryAsync(
        IOutboundMessage<string> message,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> lines = Array.Empty<string>();
        var queueEmptied = false;
        await _host.RunExclusiveAsync(
            async ct =>
            {
                // Checked inside the section, before anything is sent: a poll that waited behind
                // a reconnect must gate on the board it is about to talk to, not the one it saw
                // when it was called (Codex review on #1168).
                _host.EnsureConnected(ct);
                _host.EnsureSupported(DeviceFeature.WifiLinkStatus);

                queueEmptied = await _host.DrainErrorQueueToEmptyAsync(ErrorQueueDrainCap, ct).ConfigureAwait(false);

                lines = await _host.ExecuteTextCommandAsync(
                    () =>
                    {
                        _host.Send(message);
                        _host.Send(ScpiMessageProducer.GetSystemError);
                    },
                    cancellationToken: ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        var verdict = ErrorQueueVerdict.ReadAfterDrain(lines, queueEmptied);
        return (lines, verdict.IsRefusal ? verdict : default);
    }

    /// <summary>
    /// Translates a refusal into the exception for it: an undefined header is the firmware-gating
    /// backstop (ADR 0001), anything else a refusal of the query.
    /// </summary>
    private Exception Refusal(string command, ErrorQueueVerdict refusal, IReadOnlyList<string> lines)
    {
        if (refusal.ErrorCode is not { } code)
        {
            return new DeviceCommandFailedException(command, refusal.ErrorLine);
        }

        return code == ScpiErrorUndefinedHeader
            ? _host.CreateFeatureNotSupportedException(DeviceFeature.WifiLinkStatus, lines)
            : new DeviceCommandFailedException(command, code, refusal.ErrorLine!);
    }

    /// <summary>
    /// The first line of the reply that carries content, trimmed; <c>null</c> when there is none.
    /// Neither a volunteered error line nor the <c>SYSTem:ERRor?</c> reply is the query's answer.
    /// </summary>
    private static string? FirstReplyLine(IReadOnlyList<string> lines)
    {
        foreach (var line in lines)
        {
            if (!string.IsNullOrWhiteSpace(line)
                && !ScpiResponseClassifier.IsErrorResponseLine(line)
                && !ScpiResponseClassifier.IsSystemErrorReplyLine(line))
            {
                return line.Trim();
            }
        }

        return null;
    }
}
