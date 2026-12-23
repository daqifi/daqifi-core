using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.Capabilities;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Daqifi.Core.Internal.DiagnosticGuard;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// Reads the device's capability document, decides whether it can be trusted, and applies it.
/// Extracted from <see cref="DaqifiDevice"/> (issue #480), which keeps the public surface and
/// everything the document is applied to.
/// </summary>
internal sealed class CapabilityDocumentReader
{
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

    private readonly ICapabilityDocumentHost _host;

    /// <summary>Creates the reader for one device.</summary>
    /// <param name="host">The device whose capability document is read.</param>
    internal CapabilityDocumentReader(ICapabilityDocumentHost host)
    {
        _host = host;
    }

    /// <inheritdoc cref="DaqifiDevice.ReadCapabilityDocumentAsync"/>
    internal async Task<CapabilityDocument?> ReadCapabilityDocumentAsync(CancellationToken cancellationToken)
    {
        _host.EnsureConnected();

        if (!_host.Supports(DeviceFeature.CapabilityDocument))
        {
            SafeLog(() => _host.Logger.LogDebug(
                "[ReadCapabilityDocumentAsync] Skipped: the device does not report support for the capability document."));
            return null;
        }

        var readStoredStreamingRate = _host.Supports(DeviceFeature.StoredSampleRateQuery);

        // Both queries go out in one text exchange. Each exchange costs far more than either
        // reply does — its settle window and completion window alone are hundreds of
        // milliseconds — so a second exchange would roughly double what this adds to the
        // connect sequence, to fetch a document that measures 8 KB in ~25 ms. The version
        // is still checked before the document is *trusted*, which is what the gate is for;
        // asking for both up front only means a device on an unreadable schema transferred a
        // document that is then discarded. The stored-rate query joins them for the same
        // reason, and goes last: StoredStreamingRateReply finds its answer by its position
        // after the document.
        var lines = await _host.ExecuteTextCommandAsync(
            async token =>
            {
                _host.Send(ScpiMessageProducer.GetCapabilitiesApiVersion);
                await Task.Delay(TimeSpan.FromMilliseconds(CapabilityQuerySpacingMs), _host.TimeProvider, token).ConfigureAwait(false);
                _host.Send(ScpiMessageProducer.GetCapabilitiesJson);

                if (readStoredStreamingRate)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(CapabilityQuerySpacingMs), _host.TimeProvider, token).ConfigureAwait(false);
                    _host.Send(ScpiMessageProducer.GetStoredSampleRate);
                }
            },
            responseTimeout: CapabilityDocumentResponseTimeout,
            completionTimeout: CapabilityDocumentCompletionTimeout,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        // The reply describes the board on the connection it was read on.
        _host.ThrowIfInitializationOvertaken();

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
                _host.OnStoredStreamingRateRead(storedRateHz, rateConfigured);
            }
            else
            {
                SafeLog(() => _host.Logger.LogDebug(
                    "[ReadCapabilityDocumentAsync] The device did not report a usable stored streaming rate; keeping the current rate."));
            }
        }

        return document;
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
        var lines = await _host.ExecuteTextCommandAsync(
            _ =>
            {
                _host.Send(ScpiMessageProducer.GetCapabilitiesJson);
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
            SafeLog(() => _host.Logger.LogDebug(
                "[ReadCapabilityDocumentAsync] The device did not report a capability schema version; keeping board-derived capabilities."));
            return null;
        }

        if (apiVersion < DaqifiDevice.MinimumCapabilityDocumentApiVersion || apiVersion > DaqifiDevice.MaximumCapabilityDocumentApiVersion)
        {
            SafeLog(() => _host.Logger.LogDebug(
                "[ReadCapabilityDocumentAsync] Capability schema version {ApiVersion} is outside the supported range {MinVersion}..{MaxVersion}; keeping board-derived capabilities.",
                apiVersion,
                DaqifiDevice.MinimumCapabilityDocumentApiVersion,
                DaqifiDevice.MaximumCapabilityDocumentApiVersion));
            return null;
        }

        if (document == null)
        {
            SafeLog(() => _host.Logger.LogDebug(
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
            SafeLog(() => _host.Logger.LogDebug(
                "[ReadCapabilityDocumentAsync] The document reports schema version {DocumentVersion} but the device reported {ApiVersion}; keeping board-derived capabilities.",
                document.SchemaVersion,
                apiVersion));
            return null;
        }

        _host.UpdateMetadata(metadata => metadata.WithCapabilityDocument(document));

        // The document is also the only description of the device's DAC channels, so this is
        // the moment they can be modelled (#499).
        _host.SyncAnalogOutputChannelsFromCapabilities();

        // The document is the only place the device says what its analog readings are measured
        // in, so this is where a channel learns its unit (#501). Never overwrites a scaling a
        // caller configured, which matters because this method is re-run on every capability
        // refresh.
        var unitsApplied = CapabilityChannelUnits.Apply(_host.GetChannelsSnapshot(), document);
        if (unitsApplied > 0)
        {
            SafeLog(() => _host.Logger.LogDebug(
                "[ReadCapabilityDocumentAsync] Applied the document's unit to {ChannelCount} analog channel(s).",
                unitsApplied));
        }

        return document;
    }
}
