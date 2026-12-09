using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.Internal;
using Daqifi.Core.Firmware;

namespace Daqifi.Core.Device;

/// <summary>
/// The <see cref="IWifiChipInfoProvider"/> implementation, extracted from
/// <see cref="DaqifiStreamingDevice"/> so the device delegates rather than hosts it.
/// </summary>
internal sealed class WifiChipInfoOperations : IWifiChipInfoProvider
{
    /// <summary>
    /// How long one <c>GETChipInfo?</c> waits for its answer. Read by the test that checks
    /// <see cref="WifiChipInfoRetryOptions.TotalTimeout"/>'s default covers the default attempts.
    /// </summary>
    internal static readonly TimeSpan QueryResponseTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The inactivity window that ends the query's exchange. Longer than the 250 ms default for
    /// the reason the confirming commands give theirs (<c>ConfirmationCompletionTimeout</c>): the
    /// exchange is only complete once the trailing <c>SYSTem:ERRor?</c> reply is in, and the window
    /// starts at the first line, so it is what covers a gap between the chip info and the verdict
    /// (WiFi's gaps included).
    /// </summary>
    internal static readonly TimeSpan QueryCompletionTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The longest one attempt takes against a device whose error queue is already empty, which
    /// is the steady state: each attempt pops its own entry with the <c>SYSTem:ERRor?</c> it sends.
    /// </summary>
    /// <remarks>
    /// The drain is one <c>SYSTem:ERRor?</c> read at the default exchange timings (a first reply
    /// within 1 s, then 250 ms of quiet; a device that says nothing ends it at 1 s). The query
    /// exchange then waits up to <see cref="QueryResponseTimeout"/> for its first line and
    /// <see cref="QueryCompletionTimeout"/> of quiet after the last: 1.25 + 2 + 1 = 4.25 s. Read by
    /// the test that checks <see cref="WifiChipInfoRetryOptions.TotalTimeout"/>'s default covers
    /// the default attempts.
    /// </remarks>
    internal static TimeSpan AttemptWorstCase =>
        DaqifiDevice.DefaultTextResponseTimeout + DaqifiDevice.DefaultTextCompletionTimeout
        + QueryResponseTimeout + QueryCompletionTimeout;

    /// <summary>
    /// Cap on the drain ahead of the query, the same as the identify query's: a healthy device
    /// converges on the first read.
    /// </summary>
    private const int ErrorQueueDrainCap = 16;

    /// <summary>
    /// SCPI execution error: what <c>GETChipInfo?</c> answers while the WINC state machine has not
    /// reached INITIALIZED (#203).
    /// </summary>
    private const int ScpiErrorExecution = -200;

    private readonly IDeviceOperationHost _host;

    internal WifiChipInfoOperations(IDeviceOperationHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    /// <inheritdoc />
    public async Task<WifiChipInfo?> GetWifiChipInfoAsync(CancellationToken cancellationToken = default)
    {
        // Whether the device refused the query is read from its error queue, not from the
        // **ERROR line it volunteers today and is dropping (#991, #1162,
        // daqifi-nyquist-firmware#1274). The drain and the exchange run as one exclusive section,
        // so the entry SYSTem:ERRor? pops is this query's own when the drain read the queue down
        // to empty. Popping it also keeps a not-initialized answer from being left queued for a
        // later reader to take as its own refusal. The connection is checked inside the section,
        // so a query that waited behind a reconnect talks to the connection it checked.
        IReadOnlyList<string> lines = Array.Empty<string>();
        var queueEmptied = false;
        await _host.RunExclusiveAsync(
            async ct =>
            {
                _host.EnsureConnected(ct);

                queueEmptied = await _host.DrainErrorQueueToEmptyAsync(ErrorQueueDrainCap, ct).ConfigureAwait(false);

                lines = await _host.ExecuteTextCommandAsync(
                    () =>
                    {
                        _host.Send(ScpiMessageProducer.GetLanChipInfo);
                        _host.Send(ScpiMessageProducer.GetSystemError);
                    },
                    responseTimeout: QueryResponseTimeout,
                    completionTimeout: QueryCompletionTimeout,
                    cancellationToken: ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        if (WifiChipInfoParser.TryParseLines(lines, out var info))
        {
            return info;
        }

        // Closes #203: LAN:ENAbled=1 in saved settings but the WINC1500 state
        // machine hasn't reached INITIALIZED yet (steady-state, not the
        // post-reboot transient #144 already retries for) makes GETChipInfo?
        // refuse with -200 instead of returning JSON. Surface it distinctly
        // so the caller's retry loop can react (kick LAN:APPLY) instead of just
        // waiting out a blind delay.
        //
        // A queue reply only belongs to this query when the drain emptied the queue first; after a
        // drain that stopped early it may be an older entry, so it is not read as this query's
        // -200, though a -200 the query volunteered still is. With neither, the answer is simply
        // "unavailable", which the retry loop retries after a fresh drain.
        var verdict = ErrorQueueVerdict.ReadAfterDrain(lines, queueEmptied);
        if (verdict.ErrorCode == ScpiErrorExecution)
        {
            throw new WifiNotInitializedException(verdict.ErrorLine!);
        }

        return null;
    }
}
