using System;
using System.Linq;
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

    private readonly IDeviceOperationHost _host;

    internal WifiChipInfoOperations(IDeviceOperationHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    /// <inheritdoc />
    public async Task<WifiChipInfo?> GetWifiChipInfoAsync(CancellationToken cancellationToken = default)
    {
        _host.EnsureConnected();

        var lines = await _host.ExecuteTextCommandAsync(
            () => _host.Send(ScpiMessageProducer.GetLanChipInfo),
            responseTimeout: QueryResponseTimeout,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (WifiChipInfoParser.TryParseLines(lines, out var info))
        {
            return info;
        }

        // Closes #203: LAN:ENAbled=1 in saved settings but the WINC1500 state
        // machine hasn't reached INITIALIZED yet (steady-state, not the
        // post-reboot transient #144 already retries for) makes GETChipInfo?
        // return this specific SCPI error instead of JSON. Surface it distinctly
        // so the caller's retry loop can react (kick LAN:APPLY) instead of just
        // waiting out a blind delay.
        var errorLine = ScpiResponseClassifier.GetLastScpiErrorLine(lines);
        if (errorLine != null && ScpiResponseClassifier.TryExtractErrorCode(errorLine, out var errorCode) && errorCode == -200)
        {
            throw new WifiNotInitializedException(errorLine);
        }

        return null;
    }
}
